using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Interface IAuthorizationService
	/// </summary>
	public interface IAuthorizationService
	{
		/// <summary>
		/// Determines whether this instance [can user manage invite asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="inviteId">The invite identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserManageInviteAsync(string userId, int inviteId);

		/// <summary>
		/// Determines whether this instance [can user view call asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="callId">The call identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewCallAsync(string userId, int callId);

		Task<HashSet<int>> GetViewableCallIdsAsync(string userId, int departmentId, IEnumerable<int> callIds, CancellationToken cancellationToken);

		/// <summary>
		/// Determines whether this instance [can user edit call asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="callId">The call identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserEditCallAsync(string userId, int callId);

		/// <summary>
		/// Determines whether this instance [can user view message asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="messageId">The message identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewMessageAsync(string userId, int messageId);

		/// <summary>
		/// Determines whether this instance [can user view message] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="message">The message.</param>
		/// <returns><c>true</c> if this instance [can user view message] the specified user identifier; otherwise, <c>false</c>.</returns>
		bool CanUserViewMessage(string userId, Message message);

		/// <summary>
		/// Determines whether this instance [can user view and edit call log asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="callLogId">The call log identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewAndEditCallLogAsync(string userId, int callLogId);

		/// <summary>
		/// Determines whether this instance [can user view and edit work log asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="logId">The log identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewAndEditWorkLogAsync(string userId, int logId);

		/// <summary>
		/// Determines whether this instance [can user view payment asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="paymentId">The payment identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewPaymentAsync(string userId, int paymentId);

		/// <summary>
		/// Determines whether this instance [can user edit department group asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="departmentGroupId">The department group identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserEditDepartmentGroupAsync(string userId, int departmentGroupId);

		/// <summary>
		/// Determines whether this instance [can user edit role asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="personnelRoleId">The personnel role identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserEditRoleAsync(string userId, int personnelRoleId);

		/// <summary>
		/// Determines whether this instance [can user view role asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="personnelRoleId">The personnel role identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewRoleAsync(string userId, int personnelRoleId);

		/// <summary>
		/// Determines whether [is user valid within limits asynchronous] [the specified user identifier].
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> IsUserValidWithinLimitsAsync(string userId, int departmentId);

		/// <summary>
		/// Determines whether this instance [can user modify unit asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="unitId">The unit identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserModifyUnitAsync(string userId, int unitId);

		/// <summary>
		/// Determines whether this instance [can user view unit asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="unitId">The unit identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewUnitAsync(string userId, int unitId);

		/// <summary>
		/// Determines whether this instance [can user view user asynchronous] the specified viewer user identifier.
		/// </summary>
		/// <param name="viewerUserId">The viewer user identifier.</param>
		/// <param name="targetUserId">The target user identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewUserAsync(string viewerUserId, string targetUserId);

		/// <summary>
		/// Determines whether this instance [can group admins add users asynchronous] the specified department identifier.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanGroupAdminsAddUsersAsync(int departmentId);

		/// <summary>
		/// Determines whether this instance [can group admins remove users asynchronous] the specified department identifier.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanGroupAdminsRemoveUsersAsync(int departmentId);

		/// <summary>
		/// Determines whether this instance [can user add new user asynchronous] the specified department identifier.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="userId">The user identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserAddNewUserAsync(int departmentId, string userId);

		/// <summary>
		/// Determines whether this instance [can user delete user asynchronous] the specified department identifier.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="userId">The user identifier.</param>
		/// <param name="userIdToDelete">The user identifier to delete.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserDeleteUserAsync(int departmentId, string userId, string userIdToDelete);

		/// <summary>
		/// Determines whether this instance [can user create call asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserCreateCallAsync(string userId, int departmentId);

		/// <summary>
		/// Determines whether this instance [can user view pii asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewPIIAsync(string userId, int departmentId);

		/// <summary>
		/// Determines whether this instance [can user create note asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserCreateNoteAsync(string userId, int departmentId);

		/// <summary>
		/// Determines whether this instance [can user modify calendar entry asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="calendarItemId">The calendar item identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserModifyCalendarEntryAsync(string userId, int calendarItemId);

		/// <summary>
		/// Determines whether this instance [can user edit profile asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="editingProfileId">The editing profile identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserEditProfileAsync(string userId, int departmentId, string editingProfileId);

		/// <summary>
		/// Determines whether this instance [can user modify protocol asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="protocolId">The protocol identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserModifyProtocolAsync(string userId, int protocolId);

		/// <summary>
		/// Determines whether this instance [can user view protocol asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="protocolId">The protocol identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewProtocolAsync(string userId, int protocolId);

		/// <summary>
		/// Which of the department's trainings the member may manage (edit, see the answer key and the report, reset,
		/// delete) and open. Department admins and the roles the Create Training permission names manage every training;
		/// a group admin manages the trainings assigned only to their own group's members; anyone else who may create
		/// trainings manages the ones they created. A training is opened by its assignees and by whoever manages it.
		/// </summary>
		/// <param name="userId">The member.</param>
		/// <param name="departmentId">The member's department.</param>
		Task<TrainingManagementScope> GetTrainingManagementScopeAsync(string userId, int departmentId);

		/// <summary>
		/// Determines whether this instance [can user manage subscription asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserManageSubscriptionAsync(string userId, int departmentId);

		/// <summary>
		/// Determines whether this instance [can delete work log asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="logId">The log identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserDeleteWorkLogAsync(string userId, int logId);

		/// <summary>
		/// Determines whether this instance [can delete shift signup asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="shiftSignupId">The shift signup identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserDeleteShiftSignupAsync(string userId, int departmentId, int shiftSignupId);

		/// <summary>
		/// Which department groups the user supervises shifts for: all of them for a department admin or a
		/// department-wide shift manager (Create Shift permission set to Everyone, or to select roles the user holds),
		/// otherwise the groups (and child groups) they are a group admin of.
		/// </summary>
		Task<ShiftManagementScope> GetShiftManagementScopeAsync(string userId, int departmentId);

		/// <summary>
		/// Determines whether this instance [can view unit location asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="unitId">The unit identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewUnitLocationAsync(string userId, int unitId, int departmentId);

		/// <summary>
		/// Determines whether this instance [can view person location asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The current user identifier.</param>
		/// <param name="targetUserId">The target user identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewPersonLocationAsync(string userId, string targetUserId, int departmentId);

		/// <summary>
		/// Determines whether this instance [can view person asynchronous] the specified user identifier.
		/// </summary>
		/// <param name="userId">The current user identifier.</param>
		/// <param name="targetUserId">The target user identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> CanUserViewPersonAsync(string userId, string targetUserId, int departmentId);

		/// <summary>
		/// The subset of <paramref name="targetUserIds"/> the user may view, decided exactly as <see cref="CanUserViewPersonAsync"/>
		/// decides each one, but with the permission, the viewer's group, roles and department, and every target's group read
		/// once for the whole set.
		/// </summary>
		/// <param name="userId">The current user identifier.</param>
		/// <param name="targetUserIds">The target user identifiers.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>The viewable target user identifiers.</returns>
		Task<HashSet<string>> GetViewablePersonIdsAsync(string userId, IEnumerable<string> targetUserIds, int departmentId);

		Task<bool> CanUserDeleteCallAsync(string userId, int callId, int departmentId);

		Task<bool> CanUserCloseCallAsync(string userId, int callId, int departmentId);

		Task<bool> CanUserAddCallDataAsync(string userId, int callId, int departmentId);

		/// <summary>
		/// CanUserDeleteCallAsync and CanUserCloseCallAsync for a list of the department's calls, reading the user and the
		/// permissions once. A call missing from the answer (another department's, or outside the user's dispatch scope) allows neither.
		/// </summary>
		Task<Dictionary<int, (bool CanDelete, bool CanClose)>> GetCallDeleteAndCloseRightsAsync(string userId, int departmentId, IEnumerable<Call> calls);

		Task<bool> CanUserDeleteDepartmentAsync(string userId, int departmentId);

		Task<bool> CanUserModifyCustomStatusAsync(string userId, int customStatusId);

		Task<bool> CanUserModifyCustomStateDetailAsync(string userId, int customStateDetailId);

		Task<bool> CanUserModifyCallTypeAsync(string userId, int callTypeId);

		Task<bool> CanUserAddCallTypeAsync(string userId);

		Task<bool> CanUserAddCallPriorityAsync(string userId);

		Task<bool> CanUserDeleteCallPriorityAsync(string userId, int priorityId);

		Task<bool> CanUserEditCallPriorityAsync(string userId, int priorityId);

		Task<bool> CanUserAddUnitTypeAsync(string userId);

		Task<bool> CanUserEditUnitTypeAsync(string userId, int unitTypeId);

		Task<bool> CanUserAddCertificationTypeAsync(string userId);

		Task<bool> CanUserAddDocumentTypeAsync(string userId);

		Task<bool> CanUserDeleteCertificationTypeAsync(string userId, int certificationTypeId);

		Task<bool> CanUserDeleteDocumentTypeAsync(string userId, string documentTypeId);

		Task<bool> CanUserAddNoteTypeAsync(string userId);

		Task<bool> CanUserDeleteNoteTypeAsync(string userId, string noteTypeId);

		Task<bool> CanUserAddNoteAsync(string userId);

		Task<bool> CanUserEditNoteAsync(string userId, int noteId);

		/// <summary>
		/// Whether the user may delete the note as a member of the department: its administrators, and whoever wrote the note
		/// while it is one they can still see (<see cref="Note.CanBeDeletedBy"/>).
		/// </summary>
		Task<bool> CanUserDeleteNoteAsync(string userId, int noteId, int departmentId);

		Task<bool> CanUserViewPersonViaMatrixAsync(string userToView, string userId, int departmentId);

		Task<bool> CanUserViewPersonLocationViaMatrixAsync(string userToView, string userId, int departmentId);

		Task<bool> CanUserViewUnitViaMatrixAsync(int unitToView, string userId, int departmentId);

		Task<bool> CanUserViewUnitLocationViaMatrixAsync(int unitToView, string userId, int departmentId);

		/// <summary>
		/// The unit visibility matrix for <paramref name="permissionType"/> (ViewGroupUnits or CanSeeUnitLocations), computed
		/// now from the permission rows rather than read from the cache: the answer the cached matrix gives once it is
		/// rebuilt. For callers that need every viewer list when the cached matrix is missing or stale.
		/// </summary>
		Task<VisibilityPayloadUnits> GetLiveUnitVisibilityAsync(int departmentId, PermissionTypes permissionType);

		/// <summary>
		/// The personnel visibility matrix for <paramref name="permissionType"/> (ViewGroupUsers or CanSeePersonnelLocations),
		/// computed now from the permission rows. See <see cref="GetLiveUnitVisibilityAsync"/>.
		/// </summary>
		Task<VisibilityPayloadUsers> GetLivePersonnelVisibilityAsync(int departmentId, PermissionTypes permissionType);

		Task<bool> CanUserViewAllPeopleAsync(string userId, int departmentId);

		Task<bool> CanUserDeleteContactNoteTypeAsync(string userId, string contactNoteTypeId);

		Task<bool> CanUserEditContactNoteTypeAsync(string userId, string contactNoteTypeId);

		Task<bool> CanUserDeleteContactAsync(string userId, int departmentId);

		Task<bool> CanUserAddOrEditContactAsync(string userId, int departmentId);

		Task<bool> CanUserCreateWorkflowAsync(string userId, int departmentId);

		Task<bool> CanUserManageWorkflowCredentialAsync(string userId, int departmentId);

		Task<bool> CanUserViewWorkflowRunsAsync(string userId, int departmentId);

		/// <summary>
		/// Determines whether the specified user is a department admin or managing member of the given department.
		/// Both <paramref name="userId"/> and <paramref name="departmentId"/> must be explicitly supplied by the
		/// caller so the check is performed against the actual resource being modified, not just claims values.
		/// </summary>
		/// <param name="userId">The user identifier to verify.</param>
		/// <param name="departmentId">The department identifier of the resource being modified.</param>
		/// <returns><c>true</c> if the user is the managing member or a department admin; otherwise <c>false</c>.</returns>
		Task<bool> CanUserModifyDepartmentAsync(string userId, int departmentId);

		Task<bool> CanUserCheckInToCalendarEventAsync(string userId, int calendarItemId);

		/// <summary>
		/// Whether the user may answer an event's signup or RSVP (text reply, chatbot, inbox prompt): the event takes
		/// signups and the user is a current member of its department. Unlike <see cref="CanUserCheckInToCalendarEventAsync"/>
		/// it does not depend on the event's check-in mode: whether a member is coming is a different question from who
		/// may record attendance on the day.
		/// </summary>
		Task<bool> CanUserRsvpToCalendarEventAsync(string userId, int calendarItemId);

		Task<bool> CanUserAdminCheckInCalendarEventAsync(string userId, int calendarItemId, string targetUserId);

		Task<bool> CanUserEditCalendarCheckInAsync(string userId, string checkInId);

		Task<bool> CanUserDeleteCalendarCheckInAsync(string userId, string checkInId);

		Task<bool> CanUserViewCalendarCheckInsAsync(string userId, int calendarItemId);
	}
}

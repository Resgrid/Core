using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Identity;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Interface ICallsService
	/// </summary>
	public interface ICallsService
	{
		Task<List<Call>> SearchCallCandidatesAsync(int departmentId, CallSearchQuery query);

		/// <summary>
		/// Saves the call asynchronous.
		/// </summary>
		/// <param name="call">The call.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;Call&gt;.</returns>
		Task<Call> SaveCallAsync(Call call, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Renumbers the department's calls logged in the numbering year containing <paramref name="inYearUtc"/> (a fiscal year when
		/// the department set its start), in logged order, with the department's call number pattern. False, and nothing
		/// renumbered, when the pattern has no year (its sequence spans years).
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="inYearUtc">A moment in the year to regenerate call numbers for, such as an archived call's logged time.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> RegenerateCallNumbersAsync(int departmentId, DateTime inYearUtc,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// The number the next call logged at <paramref name="utcDate"/> would receive, without taking it. New calls take
		/// theirs in <see cref="SaveCallAsync"/>.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.String&gt;.</returns>
		Task<string> GetCurrentCallNumberAsync(DateTime utcDate, int departmentId);

		/// <summary>
		/// Gets all calls by department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;Call&gt;&gt;.</returns>
		Task<List<Call>> GetAllCallsByDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets all calls by department date range asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="startDate">The start date.</param>
		/// <param name="endDate">The end date.</param>
		/// <returns>Task&lt;List&lt;Call&gt;&gt;.</returns>
		Task<List<Call>> GetAllCallsByDepartmentDateRangeAsync(int departmentId, DateTime startDate, DateTime endDate);

		/// <summary>
		/// Gets the active calls by department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;Call&gt;&gt;.</returns>
		Task<List<Call>> GetActiveCallsByDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the latest10 active calls by department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;Call&gt;&gt;.</returns>
		Task<List<Call>> GetLatest10ActiveCallsByDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the closed calls by department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;Call&gt;&gt;.</returns>
		Task<List<Call>> GetClosedCallsByDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the closed calls by department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// /// <param name="year">The year.</param>
		/// <returns>Task&lt;List&lt;Call&gt;&gt;.</returns>
		Task<List<Call>> GetClosedCallsByDepartmentYearAsync(int departmentId, string year);

		/// <summary>
		/// Deletes the call by identifier asynchronous.
		/// </summary>
		/// <param name="callId">The call identifier.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> DeleteCallByIdAsync(int callId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Res the open call by identifier asynchronous.
		/// </summary>
		/// <param name="callId">The call identifier.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;Call&gt;.</returns>
		Task<Call> ReOpenCallByIdAsync(int callId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets the call by identifier asynchronous.
		/// </summary>
		/// <param name="callId">The call identifier.</param>
		/// <param name="bypassCache">if set to <c>true</c> [bypass cache].</param>
		/// <returns>Task&lt;Call&gt;.</returns>
		Task<List<Call>> GetCallRowsByIdsAsync(int departmentId, int[] callIds, CancellationToken cancellationToken);

		Task<Call> GetCallByIdAsync(int callId, bool bypassCache = true);

		/// <summary>
		/// Gets the today calls count asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Int32&gt;.</returns>
		Task<int> GetTodayCallsCountAsync(int departmentId);

		/// <summary>
		/// Counts the department's active calls (State Active, not deleted) with one COUNT query. No dispatch scope is
		/// applied: this is the department's total (see IBadgeCountsService for what one member can see).
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.Int32&gt;.</returns>
		Task<int> GetActiveCallsForDepartmentAsync(int departmentId);

		/// <summary>
		/// Counts the active calls a member is on: dispatched to them, their group, a role they hold or a unit they have a seat
		/// on, or the call their current status is committed to (they responded without being dispatched; a status that clears,
		/// such as available or not responding, ends it). Not a call they were released from. A call scheduled for later counts
		/// once it dispatches.
		/// </summary>
		Task<int> GetActiveCallsCountDispatchedToUserAsync(int departmentId, string userId);

		/// <summary>
		/// The ids of the active calls a member is on, by the rule <see cref="GetActiveCallsCountDispatchedToUserAsync"/> counts
		/// with: the call lists highlight them. Read fresh, never cached. Empty when they are on none.
		/// </summary>
		Task<HashSet<int>> GetActiveCallIdsDispatchedToUserAsync(int departmentId, string userId);

		/// <summary>
		/// Deletes the dispatches asynchronous.
		/// </summary>
		/// <param name="dispatches">The dispatches.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> DeleteDispatchesAsync(List<CallDispatch> dispatches,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Deletes the group dispatches asynchronous.
		/// </summary>
		/// <param name="dispatches">The dispatches.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> DeleteGroupDispatchesAsync(List<CallDispatchGroup> dispatches,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Deletes the role dispatches asynchronous.
		/// </summary>
		/// <param name="dispatches">The dispatches.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> DeleteRoleDispatchesAsync(List<CallDispatchRole> dispatches,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Deletes the unit dispatches asynchronous.
		/// </summary>
		/// <param name="dispatches">The dispatches.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> DeleteUnitDispatchesAsync(List<CallDispatchUnit> dispatches,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets the last2 month calls by department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;Call&gt;&gt;.</returns>
		Task<List<Call>> GetLast2MonthCallsByDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the call types for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;CallType&gt;&gt;.</returns>
		Task<List<CallType>> GetCallTypesForDepartmentAsync(int departmentId);

		/// <summary>
		/// The department's command definitions (incident command board templates) keyed to a call type. While any exist the
		/// call type can't be deleted: CommandDefinitions.CallTypeId is a foreign key to it with no cascade.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="callTypeId">The call type identifier.</param>
		/// <returns>The definitions using the call type; empty when none do.</returns>
		Task<List<CommandDefinition>> GetCommandDefinitionsForCallTypeAsync(int departmentId, int callTypeId);

		/// <summary>
		/// Deletes the call type asynchronous. Refused (false) while a command definition is keyed to the call type.
		/// </summary>
		/// <param name="callTypeId">The call type identifier.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> DeleteCallTypeAsync(int callTypeId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets the call type by identifier asynchronous.
		/// </summary>
		/// <param name="callTypeId">The call type identifier.</param>
		/// <returns>Task&lt;CallType&gt;.</returns>
		Task<CallType> GetCallTypeByIdAsync(int callTypeId);

		/// <summary>
		/// Saves the new call type asynchronous.
		/// </summary>
		/// <param name="callType">Type of the call.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;CallType&gt;.</returns>
		Task<CallType> SaveCallTypeAsync(CallType callType, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Generates the call from email.
		/// </summary>
		/// <param name="type">The type.</param>
		/// <param name="email">The email.</param>
		/// <param name="managingUser">The managing user.</param>
		/// <param name="users">The users.</param>
		/// <param name="department">The department.</param>
		/// <param name="activeCalls">The active calls.</param>
		/// <param name="units">The units.</param>
		/// <param name="priority">The priority.</param>
		/// <param name="activePriorities">The active priorities.</param>
		/// <param name="callTypes">The active call types.</param>
		/// <returns>Call.</returns>
		Task<Call> GenerateCallFromEmail(int type, CallEmail email, string managingUser, List<IdentityUser> users,
			Department department, List<Call> activeCalls, List<Unit> units, int priority,
			List<DepartmentCallPriority> activePriorities, List<CallType> callTypes);

		/// <summary>
		/// Saves the call note asynchronous.
		/// </summary>
		/// <param name="note">The note.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;CallNote&gt;.</returns>
		Task<CallNote> SaveCallNoteAsync(CallNote note, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets all flagged call notes for a department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;CallNote&gt;&gt;.</returns>
		Task<List<CallNote>> GetFlaggedCallNotesByDepartmentIdAsync(int departmentId);

		/// <summary>
		/// Gets all flagged call images for a department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;CallAttachment&gt;&gt;.</returns>
		Task<List<CallAttachment>> GetFlaggedCallImagesByDepartmentIdAsync(int departmentId);

		/// <summary>
		/// Gets all flagged call files (audio, files, video) for a department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;CallAttachment&gt;&gt;.</returns>
		Task<List<CallAttachment>> GetFlaggedCallFilesByDepartmentIdAsync(int departmentId);

		/// <summary>
		/// Gets the call attachment asynchronous.
		/// </summary>
		/// <param name="callAttachmentId">The call attachment identifier.</param>
		/// <returns>Task&lt;CallAttachment&gt;.</returns>
		Task<CallAttachment> GetCallAttachmentAsync(int callAttachmentId);

		/// <summary>
		/// Saves the call attachment asynchronous.
		/// </summary>
		/// <param name="attachment">The attachment.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;CallAttachment&gt;.</returns>
		Task<CallAttachment> SaveCallAttachmentAsync(CallAttachment attachment,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Marks the call dispatches as sent asynchronous.
		/// </summary>
		/// <param name="callId">The call identifier.</param>
		/// <param name="usersToMark">The users to mark.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> MarkCallDispatchesAsSentAsync(int callId, List<Guid> usersToMark);

		/// <summary>
		/// Gets all call priorities asynchronous.
		/// </summary>
		/// <returns>Task&lt;List&lt;DepartmentCallPriority&gt;&gt;.</returns>
		Task<List<DepartmentCallPriority>> GetAllCallPrioritiesAsync();

		/// <summary>
		/// Gets the call priorities by identifier asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="priorityId">The priority identifier.</param>
		/// <param name="bypassCache">if set to <c>true</c> [bypass cache].</param>
		/// <returns>Task&lt;DepartmentCallPriority&gt;.</returns>
		Task<DepartmentCallPriority> GetCallPrioritiesByIdAsync(int departmentId, int priorityId,
			bool bypassCache = false);

		/// <summary>
		/// Gets the call priorities for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="bypassCache">if set to <c>true</c> [bypass cache].</param>
		/// <returns>Task&lt;List&lt;DepartmentCallPriority&gt;&gt;.</returns>
		Task<List<DepartmentCallPriority>> GetCallPrioritiesForDepartmentAsync(int departmentId,
			bool bypassCache = false);

		/// <summary>
		/// Gets the active call priorities for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="bypassCache">if set to <c>true</c> [bypass cache].</param>
		/// <returns>Task&lt;List&lt;DepartmentCallPriority&gt;&gt;.</returns>
		Task<List<DepartmentCallPriority>> GetActiveCallPrioritiesForDepartmentAsync(int departmentId,
			bool bypassCache = false);

		/// <summary>
		/// Gets the default call priorities.
		/// </summary>
		/// <returns>List&lt;DepartmentCallPriority&gt;.</returns>
		List<DepartmentCallPriority> GetDefaultCallPriorities();

		/// <summary>
		/// Saves the call priority asynchronous.
		/// </summary>
		/// <param name="callPriority">The call priority.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;DepartmentCallPriority&gt;.</returns>
		Task<DepartmentCallPriority> SaveCallPriorityAsync(DepartmentCallPriority callPriority,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets the call protocols by call identifier asynchronous.
		/// </summary>
		/// <param name="callId">The call identifier.</param>
		/// <returns>Task&lt;List&lt;CallProtocol&gt;&gt;.</returns>
		Task<List<CallProtocol>> GetCallProtocolsByCallIdAsync(int callId);

		/// <summary>
		/// ADP catalog 39 for stored protocol rows that still hold plaintext (a save that failed between its cascade and its protected
		/// write): envelopes them for a department that encrypts new writes and writes back only the protected columns, so nothing else on
		/// the row is rewritten. A no-op for rows already enveloped and for departments that do not encrypt.
		/// </summary>
		Task ProtectStoredCallProtocolsAsync(int departmentId, IEnumerable<CallProtocol> rows, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets all the years that contain calls for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;string&gt;&gt;.</returns>
		Task<List<string>> GetCallYearsByDeptartmentAsync(int departmentId);

		/// <summary>
		/// Invalidates the call priorities for department in cache.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		void InvalidateCallPrioritiesForDepartmentInCache(int departmentId);

		/// <summary>
		/// Gets the shortened audio URL asynchronous.
		/// </summary>
		/// <param name="callId">The call identifier.</param>
		/// <param name="callAttachmentId">The call attachment identifier.</param>
		/// <returns>Task&lt;System.String&gt;.</returns>
		Task<string> GetShortenedAudioUrlAsync(int callId, int callAttachmentId);

		/// <summary>
		/// Gets the shortened call link URL.
		/// </summary>
		/// <param name="callId">The call identifier.</param>
		/// <param name="pdf">if set to <c>true</c> [PDF].</param>
		/// <param name="stationId">The station identifier.</param>
		/// <returns>System.String.</returns>
		Task<string> GetShortenedCallLinkUrl(int callId, bool pdf = false, int? stationId = null);

		/// <summary>
		/// <see cref="GetCallPdfUrl"/> through the URL shortener; an empty string when there is no link to shorten or shortening fails.
		/// </summary>
		Task<string> GetShortenedCallPdfUrl(int callId, bool pdf = false, int? stationId = null);

		/// <summary>
		/// The signed link (CallPrintLinks) to the PDF of the call printed at a station; it needs no sign-in and expires after a day.
		/// An empty string when links cannot be signed (no private ExternalLinkUrlParamPassphrase configured).
		/// </summary>
		/// <param name="callId">The call identifier.</param>
		/// <param name="pdf">Ignored: the link is always to the PDF.</param>
		/// <param name="stationId">The station (group) the printout is for, if any.</param>
		string GetCallPdfUrl(int callId, bool pdf = false, int? stationId = null);

		/// <summary>
		/// Clears the group for dispatches asynchronous.
		/// </summary>
		/// <param name="departmentGroupId">The department group identifier.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> ClearGroupForDispatchesAsync(int departmentGroupId,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Calls the state to string.
		/// </summary>
		/// <param name="state">The state.</param>
		/// <returns>System.String.</returns>
		string CallStateToString(CallStates state);

		/// <summary>
		/// Calls the color of the state to.
		/// </summary>
		/// <param name="state">The state.</param>
		/// <returns>System.String.</returns>
		string CallStateToColor(CallStates state);

		/// <summary>
		/// Calls the priority to string asynchronous.
		/// </summary>
		/// <param name="priority">The priority.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.String&gt;.</returns>
		Task<string> CallPriorityToStringAsync(int priority, int departmentId);

		/// <summary>
		/// Calls the priority to color asynchronous.
		/// </summary>
		/// <param name="priority">The priority.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;System.String&gt;.</returns>
		Task<string> CallPriorityToColorAsync(int priority, int departmentId);

		/// <summary>
		/// Populates the call data.
		/// </summary>
		/// <param name="call">The call.</param>
		/// <param name="getDispatches">if set to <c>true</c> [get dispatches].</param>
		/// <param name="getAttachments">if set to <c>true</c> [get attachments].</param>
		/// <param name="getNotes">if set to <c>true</c> [get notes].</param>
		/// <param name="getGroupDispatches">if set to <c>true</c> [get group dispatches].</param>
		/// <param name="getUnitDispatches">if set to <c>true</c> [get unit dispatches].</param>
		/// <param name="getRoleDispatches">if set to <c>true</c> [get role dispatches].</param>
		/// <param name="getProtocols">if set to <c>true</c> [get protocols].</param>
		/// <param name="getReferences">if set to <c>true</c> [get references].</param>
		/// <returns>Task&lt;Call&gt;.</returns>
		Task<Call> PopulateCallData(Call call, bool getDispatches, bool getAttachments, bool getNotes, bool getGroupDispatches, bool getUnitDispatches, bool getRoleDispatches, bool getProtocols, bool getReferences, bool getContacts, bool getVideoFeeds = false);

		/// <summary>
		/// Who is on the department's open calls changed without a call save (a unit or member released from a call): the cached
		/// call badge counts ("calls I'm on", open calls) are counted again on the next request.
		/// </summary>
		Task InvalidateOpenCallCountsAsync(int departmentId);

		Task<List<Call>> GetAllNonDispatchedScheduledCallsWithinDateRange(DateTime startDate, DateTime endDate);


		Task<List<Call>> GetAllNonDispatchedScheduledCallsByDepartmentIdAsync(int departmentId);

		/// <summary>
		/// Gets the department's pending calls (<see cref="CallStates.Pending"/>), oldest first: saved but not yet
		/// dispatched, waiting for a dispatcher to pick them up.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		Task<List<Call>> GetPendingCallsByDepartmentIdAsync(int departmentId);

		/// <summary>
		/// Claims a waiting call (pending, or scheduled and not yet sent) for dispatch by marking it dispatched in one
		/// conditional write. Only the caller that gets a claim time back may broadcast it, so two dispatchers, or a dispatcher
		/// and the scheduled-calls worker, never page the same call twice. The claim is a lease (<see cref="CallDispatchClaims"/>):
		/// end it with <see cref="CompleteCallDispatchClaimAsync"/> once the broadcast is queued, or give it back with
		/// <see cref="ReleaseCallDispatchClaimAsync"/>; one abandoned by a process that died mid-dispatch expires and the call can
		/// be claimed again.
		/// </summary>
		/// <param name="callId">The call identifier.</param>
		/// <param name="departmentId">The call's department.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		/// <returns>The claim time, which identifies this claim, or null when the call is not waiting or someone else has it.</returns>
		Task<DateTime?> TryClaimCallForDispatchAsync(int callId, int departmentId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Puts a claimed call back to waiting when its dispatch did not go out. Only the claim taken at
		/// <paramref name="claimedOn"/> is given back; a call claimed again, closed or otherwise moved on in the meantime is left
		/// as it is.
		/// </summary>
		/// <param name="callId">The call identifier.</param>
		/// <param name="departmentId">The call's department.</param>
		/// <param name="claimedOn">The claim time <see cref="TryClaimCallForDispatchAsync"/> returned.</param>
		/// <param name="state">The state to restore (Pending, or Active for a scheduled call).</param>
		/// <param name="dispatchOn">The dispatch time to restore.</param>
		/// <param name="hasBeenDispatched">The dispatched flag to restore (null for a pending call, false for a scheduled one).</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		Task<bool> ReleaseCallDispatchClaimAsync(int callId, int departmentId, DateTime claimedOn, int state, DateTime? dispatchOn, bool? hasBeenDispatched,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Ends the claim taken at <paramref name="claimedOn"/> once the call's broadcast is queued. The call stays marked
		/// dispatched; a claim left open would let the call be sent again when its lease ran out.
		/// </summary>
		/// <param name="callId">The call identifier.</param>
		/// <param name="departmentId">The call's department.</param>
		/// <param name="claimedOn">The claim time <see cref="TryClaimCallForDispatchAsync"/> returned.</param>
		/// <param name="cancellationToken">The cancellation token.</param>
		Task<bool> CompleteCallDispatchClaimAsync(int callId, int departmentId, DateTime claimedOn, CancellationToken cancellationToken = default(CancellationToken));

		Task<List<CallReference>> GetChildCallsForCallAsync(int callId);

		Task<bool> DeleteCallReferenceAsync(CallReference callReference, CancellationToken cancellationToken = default(CancellationToken));

		Task<List<Call>> GetCallsByContactIdAsync(string contactId, int departmentId);

		Task<bool> DeleteCallContactsAsync(int callId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>Direct accessor for the Call/Contact links of a call (Contacts plan Phase A, A4).</summary>
		Task<List<CallContact>> GetCallContactsByCallIdAsync(int callId);

		Task<CallVideoFeed> SaveCallVideoFeedAsync(CallVideoFeed feed, CancellationToken cancellationToken = default(CancellationToken));

		Task<CallVideoFeed> GetCallVideoFeedByIdAsync(string callVideoFeedId);

		Task<List<CallVideoFeed>> GetCallVideoFeedsByCallIdAsync(int callId);

		Task<bool> DeleteCallVideoFeedAsync(CallVideoFeed feed, string deletedByUserId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets all active calls for a department that have personnel check-in timers
		/// enabled and that the specified user has been dispatched on.
		/// </summary>
		/// <param name="userId">The ASP.NET Identity user identifier.</param>
		/// <param name="departmentId">The department to scope the search to.</param>
		/// <returns>Active calls with check-in timers dispatched to the user.</returns>
		Task<List<Call>> GetActiveCallsWithCheckInTimersForUserAsync(string userId, int departmentId);

		/// <summary>Every department's open calls with check-in timers on, ids only: the PAR sweep's work list.</summary>
		Task<List<(int DepartmentId, int CallId)>> GetOpenCallIdsWithCheckInTimersAsync(CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Unit and personnel dispatch counts for the department's dispatched active calls, keyed by call id, in one grouped
		/// query (the home dashboard's Active Calls widget; no dispatch rows are loaded).
		/// </summary>
		Task<Dictionary<int, CallDispatchCounts>> GetActiveCallDispatchCountsAsync(int departmentId, CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Note and attachment counts for those of <paramref name="callIds"/> in the department, keyed by call id, in one query that
		/// loads no notes or attachments (a call list that shows only the counts).
		/// </summary>
		Task<Dictionary<int, CallContentCounts>> GetCallContentCountsAsync(int departmentId, IEnumerable<int> callIds, CancellationToken cancellationToken = default(CancellationToken));
	}
}

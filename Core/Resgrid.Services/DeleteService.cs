using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public class DeleteService : IDeleteService
	{
		// QueueItems.Data is nvarchar(255) on SQL Server (M0020 AsString()); a longer status message
		// (an exception message) fails the whole update, losing the attempt count with it.
		private const int QueueItemDataMaxLength = 255;

		private readonly IAuthorizationService _authorizationService;
		private readonly IDepartmentsService _departmentsService;
		private readonly ICallsService _callsService;
		private readonly IActionLogsService _actionLogsService;
		private readonly IUsersService _usersService;
		private readonly IUserProfileService _userProfileService;
		private readonly IMessageService _messageService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IWorkLogsService _workLogsService;
		private readonly IUserStateService _userStateService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IDistributionListsService _distributionListsService;
		private readonly IShiftsService _shiftsService;
		private readonly IUnitsService _unitsService;
		private readonly ICertificationService _certificationService;
		private readonly ILogService _logService;
		private readonly IInventoryService _inventoryService;
		private readonly IEventAggregator _eventAggregator;
		private readonly IAddressService _addressService;
		private readonly IQueueService _queueService;
		private readonly IEmailService _emailService;
		private readonly IDeleteRepository _deleteRepository;
		private readonly IAuditLogsRepository _auditLogsRepository;
		private readonly IScheduledTasksService _scheduledTasksService;
		private readonly IUserSessionService _userSessionService;
		private readonly IDepartmentMemberSensitiveDataService _memberSensitiveDataService;
		private readonly IDepartmentMemberEmergencyContactService _emergencyContactService;
		private readonly IInventoryStore _inventoryStore;
		private readonly Resgrid.Model.Repositories.Queries.IUnitOfWork _inventoryUnitOfWork;
		private readonly IDeploymentService _deploymentService;
		private readonly IDeploymentPersonnelRepository _deploymentPersonnel;
		private readonly IWorkforceService _workforceService;
		private readonly IMfaAccountCleanupService _mfaAccountCleanup;
		private readonly IEmailMarketingService _emailMarketingService;
		private readonly IRmsDepartmentCutoversRepository _rmsCutovers;
		private readonly IRmsRecordLegalHoldsRepository _rmsLegalHolds;
		private readonly INovuProvider _novuProvider;
		private readonly IDepartmentPhoneNumbersService _departmentPhoneNumbers;
		private readonly IRosterShareService _rosterShareService;

		// How many Novu subscriber deletes run at once when a department is deleted.
		private const int PushSubscriberDeleteParallelism = 4;

		public DeleteService(IAuthorizationService authorizationService, IDepartmentsService departmentsService,
			ICallsService callsService, IActionLogsService actionLogsService, IUsersService usersService,
			IUserProfileService userProfileService, IMessageService messageService, IDepartmentGroupsService departmentGroupsService,
			IWorkLogsService workLogsService, IUserStateService userStateService, IPersonnelRolesService personnelRolesService,
			IDistributionListsService distributionListsService, IShiftsService shiftsService, IUnitsService unitsService,
			ICertificationService certificationService, ILogService logService, IInventoryService inventoryService,
			IEventAggregator eventAggregator, IAddressService addressService, IQueueService queueService, IEmailService emailService,
			IDeleteRepository deleteRepository, IAuditLogsRepository auditLogsRepository,
			IScheduledTasksService scheduledTasksService, IUserSessionService userSessionService,
			IDepartmentMemberSensitiveDataService memberSensitiveDataService,
			IDepartmentMemberEmergencyContactService emergencyContactService,
			IInventoryStore inventoryStore = null, Resgrid.Model.Repositories.Queries.IUnitOfWork inventoryUnitOfWork = null,
			IDeploymentService deploymentService = null, IDeploymentPersonnelRepository deploymentPersonnel = null, IWorkforceService workforceService = null,
			IMfaAccountCleanupService mfaAccountCleanup = null, IEmailMarketingService emailMarketingService = null,
			IRmsDepartmentCutoversRepository rmsCutovers = null, IRmsRecordLegalHoldsRepository rmsLegalHolds = null,
			INovuProvider novuProvider = null, IDepartmentPhoneNumbersService departmentPhoneNumbers = null, IRosterShareService rosterShareService = null)
		{
			_novuProvider = novuProvider;
			_departmentPhoneNumbers = departmentPhoneNumbers;
			_rosterShareService = rosterShareService;
			_rmsCutovers = rmsCutovers;
			_rmsLegalHolds = rmsLegalHolds;
			_mfaAccountCleanup = mfaAccountCleanup;
			_emailMarketingService = emailMarketingService;
			_deploymentService = deploymentService;
			_deploymentPersonnel = deploymentPersonnel;
			_workforceService = workforceService;
			_authorizationService = authorizationService;
			_departmentsService = departmentsService;
			_callsService = callsService;
			_actionLogsService = actionLogsService;
			_usersService = usersService;
			_userProfileService = userProfileService;
			_messageService = messageService;
			_departmentGroupsService = departmentGroupsService;
			_workLogsService = workLogsService;
			_userStateService = userStateService;
			_personnelRolesService = personnelRolesService;
			_distributionListsService = distributionListsService;
			_shiftsService = shiftsService;
			_unitsService = unitsService;
			_certificationService = certificationService;
			_logService = logService;
			_inventoryService = inventoryService;
			_eventAggregator = eventAggregator;
			_addressService = addressService;
			_queueService = queueService;
			_emailService = emailService;
			_deleteRepository = deleteRepository;
			_auditLogsRepository = auditLogsRepository;
			_scheduledTasksService = scheduledTasksService;
			_userSessionService = userSessionService;
			_memberSensitiveDataService = memberSensitiveDataService;
			_emergencyContactService = emergencyContactService;
			_inventoryStore = inventoryStore;
			_inventoryUnitOfWork = inventoryUnitOfWork;
		}

		public async Task<DeleteUserResults> DeleteUserAsync(int departmentId, string authorizingUserId, string userIdToDelete, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (!await _authorizationService.CanUserDeleteUserAsync(departmentId, authorizingUserId, userIdToDelete))
				return DeleteUserResults.UnAuthroized;

			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);

			if (department != null && department.ManagingUserId == userIdToDelete)
				return DeleteUserResults.UserIsManagingDepartmentAdmin;

			var memberships = await _departmentsService.GetAllDepartmentsForUserAsync(userIdToDelete);
			var hasOtherActiveMemberships = memberships != null && memberships.Any(x => x.DepartmentId != departmentId && !x.IsDeleted);

			if (!hasOtherActiveMemberships)
			{
				// This is the user's only department: deactivate the whole account (same flow as the
				// self-service "Delete My Account") so we don't strand a login with no departments.
				return await DeactivateUserAccountCoreAsync(userIdToDelete, departmentId, null, null, authorizingUserId, cancellationToken);
			}

			// The user belongs to other departments: revoke this department's access and
			// communications only. Their account, login and PII stay untouched so they can
			// keep using their remaining departments.
			await RevokeDepartmentAccessAsync(userIdToDelete, departmentId, authorizingUserId, cancellationToken);

			return DeleteUserResults.NoFailure;
		}

		public async Task<bool> RevokeDepartmentAccessAsync(string userId, int departmentId, string revokingUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			cancellationToken = RunToCompletionOnceWriting(cancellationToken);

			// Strip everything that would keep the department reaching the user: roles,
			// group memberships, distribution lists and their scheduled automations
			// (status changes, staffing changes, report deliveries) for this department.
			await _personnelRolesService.RemoveUserFromAllRolesAsync(userId, departmentId, cancellationToken);
			await _departmentGroupsService.DeleteUserFromGroupsAsync(userId, departmentId, cancellationToken);
			await _distributionListsService.RemoveUserFromAllListsInDepartmentAsync(userId, departmentId, cancellationToken);
			await _scheduledTasksService.DeleteAllTasksForUserInDepartmentAsync(userId, departmentId, cancellationToken);
			await ReleaseOperationalAssignmentsAsync(userId, departmentId, revokingUserId ?? userId, cancellationToken);

			// Department-scoped personal data goes with the membership (ADP plan 5.1). Before the
			// relocation these values lived on the global profile and a revoked member simply stopped
			// being reachable; now the department holds the only copy of their identification number,
			// address and next-of-kin details, so leaving the rows behind would retain a former
			// member's personal data under a department that no longer has any relationship with them.
			await _memberSensitiveDataService.DeleteForMemberAsync(departmentId, userId, cancellationToken);
			await _emergencyContactService.DeleteAllForMemberAsync(departmentId, userId, cancellationToken);

			// Soft-delete the membership last (this also writes the audit event and clears caches).
			var member = await _departmentsService.DeleteUserAsync(departmentId, userId, revokingUserId, cancellationToken);
			if (member != null && member.IsDeleted)
			{
				// Ahead of the session revocation, which rethrows: the devices stop receiving pushes either way.
				await RemoveMemberPushSubscribersAsync(userId, new[] { departmentId });

				try
				{
					await _userSessionService.RevokeDepartmentSessionsAsync(userId, departmentId,
						UserSessionRevocationReason.MembershipDisabled, cancellationToken);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex,
						$"Operation=RevokeDepartmentSessionsAsync; UserId={userId}; DepartmentId={departmentId}");
					throw;
				}
			}

			return member != null && member.IsDeleted;
		}

		/// <summary>
		/// A member removal is a run of separate writes with no transaction around it, so the caller's token is honoured
		/// only up to the first one. Stopping part-way is worse than finishing: the web caller passes the request's abort
		/// token, and an admin's browser going away once left the memberships soft-deleted with the login, sessions and
		/// security stamp still live, and the member gone from the personnel list so nobody could run the removal again.
		/// </summary>
		private static CancellationToken RunToCompletionOnceWriting(CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return CancellationToken.None;
		}

		/// <summary>
		/// Ends what would keep a removed member working in the department after the membership is gone: seats on open
		/// deployments (a time report prefills a billable line for every active seat) and open workforce employment (the
		/// current MARS salary-survey and pay-data counts). Seats are released through DeploymentService, which audits the
		/// roster change and raises the roster workflow event; a closed deployment's roster is history and is left alone.
		/// Employment is end-dated on the department's local removal day, never deleted, so past-period statutory data
		/// (CRD pay data, MARS F-42 rosters, time reports) keeps the member. Runs before the membership is soft-deleted, so a
		/// failure leaves the removal retryable.
		/// </summary>
		private async Task ReleaseOperationalAssignmentsAsync(string userId, int departmentId, string actingUserId, CancellationToken cancellationToken)
		{
			if (_deploymentPersonnel != null && _deploymentService != null)
			{
				foreach (var seat in (await _deploymentPersonnel.GetForUserAsync(departmentId, userId) ?? Enumerable.Empty<Resgrid.Model.Invoicing.DeploymentPersonnel>()).Where(p => p.IsActive).ToList())
				{
					try { await _deploymentService.RemovePersonnelAsync(seat.DeploymentPersonnelId, departmentId, actingUserId, null, null, cancellationToken); }
					catch (InvalidOperationException ex) when (ex.Message is "deployments_closed" or "deployments_not_found") { }
				}
			}

			if (_workforceService != null)
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);
				var removalDay = department == null ? DateTime.UtcNow.Date : DateTime.UtcNow.TimeConverter(department).Date;
				await _workforceService.EndEmploymentsForMemberAsync(departmentId, userId, removalDay, actingUserId, cancellationToken);
			}

			// Shifts plan §12.5 SM1 "on member removal: feed tokens revoked": the member's shift calendar feed stops. Department feeds, links
			// and displays the member created belong to the department and stay. Best effort: the feed also stops at once on its own, because
			// resolving a member calendar requires a current membership.
			if (_rosterShareService != null)
			{
				try { await _rosterShareService.RevokeForMemberAsync(departmentId, userId, actingUserId, cancellationToken); }
				catch (Exception ex) { Logging.LogException(ex, $"DeleteService::Revoking the shift calendar feed of removed member {userId} in DepartmentId {departmentId} failed."); }
			}
		}

		/// <summary>
		/// Nothing tells a removed member's phones and browsers that the membership is gone, so their Novu subscribers in
		/// each department they left (Responder user, IC user and Dispatch user) are deleted, taking every device token with
		/// them. Best-effort and never throws: the membership is already gone. A reactivated member's apps create the
		/// subscribers again the next time they register.
		/// </summary>
		private async Task RemoveMemberPushSubscribersAsync(string userId, IEnumerable<int> departmentIds)
		{
			if (_novuProvider == null || string.IsNullOrWhiteSpace(userId))
				return;

			foreach (var departmentId in departmentIds.Distinct())
			{
				try
				{
					var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);
					if (string.IsNullOrWhiteSpace(department?.Code))
						continue;

					var userRemoved = await _novuProvider.DeleteUserSubscriber(userId, department.Code);
					var icRemoved = await _novuProvider.DeleteICUserSubscriber(userId, department.Code);
					var dispatchRemoved = await _novuProvider.DeleteDispatchUserSubscriber(userId, department.Code);

					if (!userRemoved || !icRemoved || !dispatchRemoved)
						Logging.LogError($"DeleteService::The push subscribers of removed member {userId} in DepartmentId {departmentId} could not all be removed; their devices may keep receiving the department's pushes.");
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"DeleteService::Removing the push subscribers of removed member {userId} in DepartmentId {departmentId} failed.");
				}
			}
		}

		public async Task<DeleteUserResults> DeleteUserAccountAsync(int departmentId, string authorizingUserId, string userIdToDelete, string ipAddress, string userAgent, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (authorizingUserId != userIdToDelete)
				return DeleteUserResults.UnAuthroized;

			return await DeactivateUserAccountCoreAsync(userIdToDelete, departmentId, ipAddress, userAgent, authorizingUserId, cancellationToken);
		}

		private async Task<DeleteUserResults> DeactivateUserAccountCoreAsync(string userIdToDelete, int departmentId, string ipAddress, string userAgent, string actingUserId, CancellationToken cancellationToken)
		{
			var departments = await _departmentsService.GetAllDepartmentsForUserAsync(userIdToDelete);

			if (departments != null && departments.Any())
			{
				// Check every membership before mutating anything, and check the department each
				// membership actually points at -- not just the user's primary department -- so we
				// never leave a half-deleted account behind an early return.
				foreach (var dm in departments)
				{
					var dep = await _departmentsService.GetDepartmentByIdAsync(dm.DepartmentId);

					if (dep != null && dep.ManagingUserId == userIdToDelete)
						return DeleteUserResults.UserIsManagingDepartmentAdmin;
				}
			}

			cancellationToken = RunToCompletionOnceWriting(cancellationToken);

			if (departments != null && departments.Any())
			{
				// Strip roles and group memberships before touching the membership rows so a
				// failure part-way through leaves the memberships intact and the whole
				// operation retryable (mirrors the ordering in RevokeDepartmentAccessAsync).
				foreach (var dm in departments)
				{
					await _personnelRolesService.RemoveUserFromAllRolesAsync(userIdToDelete, dm.DepartmentId, cancellationToken);
					await _departmentGroupsService.DeleteUserFromGroupsAsync(userIdToDelete, dm.DepartmentId, cancellationToken);

					// Department-scoped personal data (ADP plan 5.1). Since the identification number
					// and addresses moved off the global profile, these rows are the only copy — the
					// profile scrub below no longer reaches them, and neither does deleting the
					// legacy Addresses rows.
					await _memberSensitiveDataService.DeleteForMemberAsync(dm.DepartmentId, userIdToDelete, cancellationToken);
					await _emergencyContactService.DeleteAllForMemberAsync(dm.DepartmentId, userIdToDelete, cancellationToken);
					await ReleaseOperationalAssignmentsAsync(userIdToDelete, dm.DepartmentId, actingUserId ?? userIdToDelete, cancellationToken);
				}
			}

			// Kill every remaining automation and subscription for the user across all
			// departments: distribution lists, scheduled status/staffing changes and
			// scheduled report deliveries. Still runs before the membership rows are
			// soft-deleted below so a failure here keeps the operation retryable.
			await _distributionListsService.RemoveUserFromAllListsAsync(userIdToDelete, cancellationToken);
			await _scheduledTasksService.DeleteAllTasksForUserAsync(userIdToDelete, cancellationToken);

			if (departments != null && departments.Any())
			{
				foreach (var dm in departments)
				{
					var auditEvent = new AuditEvent();
					auditEvent.Before = dm.CloneJsonToString();
					auditEvent.DepartmentId = dm.DepartmentId;
					auditEvent.UserId = userIdToDelete;
					auditEvent.Type = AuditLogTypes.UserAccountDeleted;

					dm.IsDeleted = true;
					dm.IsAdmin = false;
					dm.IsHidden = true;
					dm.IsDefault = false;
					dm.IsActive = false;
					dm.IsDisabled = true;

					auditEvent.After = dm.CloneJsonToString();
					auditEvent.Successful = true;
					auditEvent.IpAddress = ipAddress;
					auditEvent.ServerName = Environment.MachineName;
					auditEvent.UserAgent = userAgent;
					_eventAggregator.SendMessage<AuditEvent>(auditEvent);

					await _departmentsService.SaveDepartmentMemberAsync(dm, cancellationToken);
				}

				await RemoveMemberPushSubscribersAsync(userIdToDelete, departments.Select(d => d.DepartmentId));
			}

			var userProfile = await _userProfileService.GetProfileByUserIdAsync(userIdToDelete, true);

			if (userProfile != null)
			{
				userProfile.MobileCarrier = 0;
				userProfile.MobileNumber = null;
				userProfile.SendPush = false;
				userProfile.SendEmail = false;
				userProfile.SendSms = false;
				userProfile.SendMessageEmail = false;
				userProfile.SendMessagePush = false;
				userProfile.SendMessageSms = false;
				userProfile.SendNotificationEmail = false;
				userProfile.SendNotificationPush = false;
				userProfile.SendNotificationSms = false;
				userProfile.DoNotRecieveNewsletters = true;
				userProfile.HomeNumber = null;
				userProfile.VoiceForCall = false;
				userProfile.VoiceCallHome = false;
				userProfile.VoiceCallMobile = false;
				userProfile.MembershipEmail = null;
				userProfile.EmailVerified = false;
				userProfile.MobileNumberVerified = false;
				userProfile.HomeNumberVerified = false;
				userProfile.EmailVerificationCode = null;
				userProfile.MobileVerificationCode = null;
				userProfile.HomeVerificationCode = null;
				userProfile.CalendarSyncToken = null;
				userProfile.SecurityPin = null;
				userProfile.SecurityPinEnabled = false;

				// M0141 (contract) cleared these links; a member's addresses live on their
				// department-scoped DepartmentMemberSensitiveData rows, which this service deletes
				// with the rest of the department data. Kept as a defensive sweep for any row a
				// pre-contract deployment left behind.
				if (userProfile.HomeAddressId.HasValue)
					await _addressService.DeleteAddress(userProfile.HomeAddressId.Value, cancellationToken);

				if (userProfile.MailingAddressId.HasValue)
					await _addressService.DeleteAddress(userProfile.MailingAddressId.Value, cancellationToken);

				await _userProfileService.SaveProfileAsync(departmentId, userProfile, cancellationToken);
			}

			// The account is opted out of newsletters above; unsubscribe it on the email marketing platform too, while
			// the login still carries the email address the contact may be keyed by.
			if (_emailMarketingService != null)
				await _emailMarketingService.SyncNewsletterPreferenceAsync(userIdToDelete, true, cancellationToken);

			await _userSessionService.RevokeAllAsync(userIdToDelete, userIdToDelete,
				UserSessionRevocationReason.AccountDeactivated, System.DateTime.UtcNow, cancellationToken);
			await _usersService.ClearOutUserLoginAsync(userIdToDelete);

			// Passkeys, evidence, pending challenges and approvals, notices and recovery state (passkey plan section 6.4).
			if (_mfaAccountCleanup != null)
				await _mfaAccountCleanup.RemoveForDeletedAccountAsync(userIdToDelete, actingUserId, cancellationToken);

			return DeleteUserResults.NoFailure;
		}

		public async Task<DeleteGroupResults> DeleteGroupAsync(int departmentGroupId, int departmentId, string currentUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (!await _authorizationService.CanUserEditDepartmentGroupAsync(currentUserId, departmentGroupId))
				return DeleteGroupResults.UnAuthorized;

			// Check retained inventory evidence before clearing any group associations, under the same department lock as posting.
			await InventoryHolderRetention.DeleteAsync(_inventoryStore, _inventoryUnitOfWork, departmentId, departmentGroupId, false, async () =>
			{
			await _callsService.ClearGroupForDispatchesAsync(departmentGroupId, cancellationToken);
			await _workLogsService.ClearGroupForLogsAsync(departmentGroupId, cancellationToken);
			await _unitsService.ClearGroupForUnitsAsync(departmentGroupId, cancellationToken);
			await _shiftsService.DeleteShiftGroupsByGroupIdAsync(departmentGroupId, cancellationToken);
			await _inventoryService.DeleteInventoriesByGroupIdAsync(departmentGroupId, departmentId, cancellationToken);
			await _departmentGroupsService.DeleteGroupMembersByGroupIdAsync(departmentGroupId, departmentId, cancellationToken);
			await _departmentGroupsService.DeleteGroupByIdAsync(departmentGroupId, cancellationToken);
			return true;
			}, cancellationToken);

			return DeleteGroupResults.NoFailure;
		}

		public async Task<DeleteDepartmentResults> DeleteDepartment(int departmentId, string authorizingUserId, string ipAddress, string userAgent, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (!await _authorizationService.CanUserDeleteDepartmentAsync(authorizingUserId, departmentId))
				return DeleteDepartmentResults.UnAuthorized;

			// Only one pending deletion request per department; don't stack duplicates (and their emails).
			var existingRequest = await _queueService.GetPendingDeleteDepartmentQueueItemAsync(departmentId);
			if (existingRequest != null)
				return DeleteDepartmentResults.NoFailure;

			var result = await _queueService.EnqueuePendingDeleteDepartmentAsync(departmentId, authorizingUserId, cancellationToken);

			var auditEvent = new AuditEvent();
			auditEvent.Before = null;
			auditEvent.DepartmentId = departmentId;
			auditEvent.UserId = authorizingUserId;
			auditEvent.Type = AuditLogTypes.DeleteDepartmentRequested;
			auditEvent.After = result?.CloneJsonToString();
			auditEvent.Successful = true;
			auditEvent.IpAddress = ipAddress;
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = userAgent;
			_eventAggregator.SendMessage<AuditEvent>(auditEvent);

			if (result != null)
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);
				await SendDeleteDepartmentEmailToAllAdminsAsync(department, result);
			}

			return DeleteDepartmentResults.NoFailure;
		}

		public async Task<DeleteDepartmentResults> HandlePendingDepartmentDeletionRequestAsync(QueueItem item, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (!int.TryParse(item.SourceId, out var departmentId))
			{
				Logging.LogError($"DeleteService::Pending department deletion QueueItemId {item.QueueItemId} has a malformed SourceId '{item.SourceId}'; setting a terminal state so it is not retried.");
				await SetTerminalQueueItemStateAsync(item, $"Department deletion failed: malformed SourceId '{item.SourceId}'.", cancellationToken);

				return DeleteDepartmentResults.Failure;
			}

			if (!item.ToBeCompletedOn.HasValue)
				return DeleteDepartmentResults.Failure;

			var now = DateTime.UtcNow;

			if (!await _authorizationService.CanUserDeleteDepartmentAsync(item.QueuedByUserId, departmentId))
			{
				// A past-due item whose requester is no longer the managing user can never execute;
				// finalize it so it stops looping in the pending set (a current admin can still
				// cancel a not-yet-due item from department settings instead).
				if (now >= item.ToBeCompletedOn.Value)
					await SetTerminalQueueItemStateAsync(item, $"Department deletion abandoned: requesting user {item.QueuedByUserId} is no longer the managing user.", cancellationToken);

				return DeleteDepartmentResults.UnAuthorized;
			}

			if (now >= item.ToBeCompletedOn.Value)
			{
				/*
				 * You have a pending department deletion request and it can be executed now.
				 */

				try
				{
					Logging.LogInfo($"DeleteService::Executing pending department deletion for DepartmentId {item.SourceId}, requested by UserId {item.QueuedByUserId} on {item.QueuedOn:u}, scheduled for {item.ToBeCompletedOn:u}");

					// Read before the purge: once the department's rows are gone nothing names its push subscribers.
					var pushSubscribers = await GetDepartmentPushSubscribersAsync(departmentId);
					// Likewise its dedicated numbers (Dedicated Number add-on): the purge deletes the only record of their carrier ids.
					var heldNumbers = await GetDepartmentHeldNumbersAsync(departmentId);

					var result = await _deleteRepository.DeleteDepartmentAndUsersAsync(departmentId);
					if (!result) throw new InvalidOperationException("Department deletion is not supported by the configured database provider.");

					// The purge committed (a deferred or failed one throws above and keeps the department and its number), and the carrier
					// ids now exist only in heldNumbers: return the numbers before anything below can throw. A failed audit or queue write
					// sends this attempt to the retry path, and a retry finds no department rows and so no numbers to release. Best effort,
					// never throws; every outcome is logged with the carrier id for a manual release.
					await ReleaseDepartmentNumbersAsync(departmentId, heldNumbers);

					// Write the execution audit record only after the delete succeeds: retried
					// attempts must not each leave an "executed" row. The row is written directly
					// (not via the queued audit events, which resolve the now-deleted user profile
					// when processed), and AuditLogs are not deleted with the department, so it
					// survives as the durable trail for the actual deletion.
					await WriteDepartmentDeletionExecutedAuditLogAsync(item, departmentId, cancellationToken);

					item.CompletedOn = DateTime.UtcNow;
					item.Data = "Department deletion executed by the system.";
					var result2 = await _queueService.UpdateQueueItem(item, cancellationToken);

					// Only once the deletion is recorded as done: a deferred or failed purge leaves the department, and
					// its people still need their pushes. Never throws, so it cannot turn a completed deletion into a retry.
					await RemoveDepartmentPushSubscribersAsync(departmentId, pushSubscribers, cancellationToken);
				}
				catch (DepartmentDeletionDeferredException deferred)
				{
					// An active legal hold blocks department purge. The transaction rolled back; keep the request pending
					// without spending an attempt so it completes on the first poll after the hold is released.
					Logging.LogInfo($"DeleteService::Department deletion for DepartmentId {departmentId} deferred: {deferred.Message}");
					item.Data = $"Department deletion deferred: {deferred.Message}".Truncate(QueueItemDataMaxLength);

					try
					{
						await _queueService.UpdateQueueItem(item, cancellationToken);
					}
					catch (Exception updateEx)
					{
						Logging.LogException(updateEx, $"DeleteService::Failed to persist deferred state for department deletion QueueItemId {item.QueueItemId}");
					}

					return DeleteDepartmentResults.Failure;
				}
				catch (Exception e)
				{
					Logging.LogException(e);
					Logging.SendExceptionEmail(e, "DeleteDepartment", departmentId);

					// Bounded retry: a transient failure (DB timeout/deadlock) must not permanently
					// abort a scheduled deletion. The item stays pending (CompletedOn null) and is
					// retried on the next poll until the attempt budget is exhausted; only then set
					// a terminal state so it stops re-queuing.
					const int maxAttempts = 5;
					item.AttemptCount += 1;

					if (item.AttemptCount >= maxAttempts)
					{
						await SetTerminalQueueItemStateAsync(item, $"Department deletion permanently failed after {item.AttemptCount} attempts: {e.Message}", cancellationToken);
					}
					else
					{
						item.Data = $"Department deletion attempt {item.AttemptCount} failed: {e.Message}".Truncate(QueueItemDataMaxLength);

						try
						{
							await _queueService.UpdateQueueItem(item, cancellationToken);
						}
						catch (Exception updateEx)
						{
							// Persisting the retry state failed; the item stays pending and is retried
							// next poll regardless, but don't let this mask the original exception or
							// abort the worker's processing of other pending items.
							Logging.LogException(updateEx, $"DeleteService::Failed to persist retry state for department deletion QueueItemId {item.QueueItemId}");
						}
					}

					return DeleteDepartmentResults.Failure;
				}
			}
			else if (now.Date >= item.ToBeCompletedOn.Value.Date && item.ReminderCount < 3)
			{
				/*
				 * Deletion is scheduled for today (final reminder).
				 */
				await SendDeleteDepartmentReminderAndMarkAsync(item, departmentId, 3, cancellationToken);
			}
			else if (now >= item.ToBeCompletedOn.Value.AddDays(-5) && item.ReminderCount < 2)
			{
				/*
				 * Deletion is within 5 days and the 5-day reminder has not been sent yet.
				 */
				await SendDeleteDepartmentReminderAndMarkAsync(item, departmentId, 2, cancellationToken);
			}
			else if (now >= item.ToBeCompletedOn.Value.AddDays(-14) && item.ReminderCount < 1)
			{
				/*
				 * Deletion is within 14 days and the 14-day reminder has not been sent yet.
				 */
				await SendDeleteDepartmentReminderAndMarkAsync(item, departmentId, 1, cancellationToken);
			}

			return DeleteDepartmentResults.NoFailure;
		}

		private async Task SendDeleteDepartmentReminderAndMarkAsync(QueueItem item, int departmentId, int reminderLevel, CancellationToken cancellationToken)
		{
			await SendDeleteDepartmentReminderToAllAdminsAsync(item, departmentId);
			item.ReminderCount = reminderLevel;
			await _queueService.UpdateQueueItem(item, cancellationToken);
		}

		private async Task SendDeleteDepartmentReminderToAllAdminsAsync(QueueItem item, int departmentId)
		{
			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);
			await SendDeleteDepartmentEmailToAllAdminsAsync(department, item);
		}

		/// <summary>The Novu subscribers a department's people and units were registered under, keyed by its code.</summary>
		private sealed class DepartmentPushSubscribers
		{
			public string Code { get; init; }
			public List<string> UserIds { get; init; }
			public List<int> UnitIds { get; init; }
		}

		/// <summary>
		/// Every member (removed members included: their subscriber can still hold a phone) and every unit (deleted
		/// units included). Null when there is nothing to remove or the read failed; the deletion goes ahead either way.
		/// </summary>
		/// <summary>The department's numbers still held at the carrier (Provisioning, Active, Lapsed); empty when none or unreadable.</summary>
		private async Task<List<DepartmentPhoneNumber>> GetDepartmentHeldNumbersAsync(int departmentId)
		{
			if (_departmentPhoneNumbers == null)
				return new List<DepartmentPhoneNumber>();

			try
			{
				var held = (await _departmentPhoneNumbers.GetAllForDepartmentAsync(departmentId) ?? new List<DepartmentPhoneNumber>())
					.Where(n => n != null && n.IsHeld && !string.IsNullOrWhiteSpace(n.ProviderNumberId)).ToList();
				foreach (var number in held)
					Logging.LogInfo($"DeleteService::Department {departmentId} deletion will release dedicated number {number.PhoneNumber} ({number.ProviderNumberId}).");
				return held;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"DeleteService::Unable to read dedicated numbers for DepartmentId {departmentId}; release any at the carrier by hand.");
				return new List<DepartmentPhoneNumber>();
			}
		}

		private async Task ReleaseDepartmentNumbersAsync(int departmentId, List<DepartmentPhoneNumber> numbers)
		{
			if (_departmentPhoneNumbers == null || numbers == null || numbers.Count == 0)
				return;

			try
			{
				// The deletion is already committed: the carrier call must finish even if the worker is stopping.
				await _departmentPhoneNumbers.ReleaseAtCarrierAsync(numbers, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"DeleteService::Dedicated numbers of deleted DepartmentId {departmentId} could not be released; release them at the carrier by hand.");
			}
		}

		private async Task<DepartmentPushSubscribers> GetDepartmentPushSubscribersAsync(int departmentId)
		{
			if (_novuProvider == null)
				return null;

			try
			{
				var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);
				if (string.IsNullOrWhiteSpace(department?.Code))
					return null;

				var members = await _departmentsService.GetAllMembersForDepartmentIncludingDeletedAsync(departmentId) ?? new List<DepartmentMember>();
				var units = await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(departmentId) ?? new List<Unit>();

				return new DepartmentPushSubscribers
				{
					Code = department.Code,
					UserIds = members.Select(m => m.UserId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
					UnitIds = units.Select(u => u.UnitId).Distinct().ToList()
				};
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"DeleteService::Could not read the push subscribers of DepartmentId {departmentId}; its Novu subscribers will be left in place.");
				return null;
			}
		}

		/// <summary>
		/// Deletes the department's Novu subscribers (Responder user, IC user, Dispatch user and unit), taking every phone's
		/// and browser's token with them, so nothing keeps receiving a deleted department's pushes. Best-effort and
		/// never throws: the department is already gone, and nothing is left to name these subscribers on a retry.
		/// </summary>
		private async Task RemoveDepartmentPushSubscribersAsync(int departmentId, DepartmentPushSubscribers subscribers, CancellationToken cancellationToken)
		{
			if (subscribers == null)
				return;

			var deletes = new List<(string Name, Func<Task<bool>> Delete)>();
			foreach (var userId in subscribers.UserIds)
			{
				deletes.Add(($"{subscribers.Code}_User_{userId}", () => _novuProvider.DeleteUserSubscriber(userId, subscribers.Code)));
				deletes.Add(($"{subscribers.Code}_IC_User_{userId}", () => _novuProvider.DeleteICUserSubscriber(userId, subscribers.Code)));
				deletes.Add(($"{subscribers.Code}_Dispatch_User_{userId}", () => _novuProvider.DeleteDispatchUserSubscriber(userId, subscribers.Code)));
			}
			foreach (var unitId in subscribers.UnitIds)
				deletes.Add(($"{subscribers.Code}_Unit_{unitId}", () => _novuProvider.DeleteUnitSubscriber(unitId, subscribers.Code)));

			var failed = new System.Collections.Concurrent.ConcurrentBag<string>();

			try
			{
				await Parallel.ForEachAsync(deletes, new ParallelOptions { MaxDegreeOfParallelism = PushSubscriberDeleteParallelism, CancellationToken = cancellationToken },
					async (delete, _) =>
					{
						try
						{
							if (!await delete.Delete())
								failed.Add(delete.Name);
						}
						catch (Exception ex)
						{
							Logging.LogException(ex, $"DeleteService::Deleting Novu subscriber {delete.Name} of deleted DepartmentId {departmentId} failed.");
							failed.Add(delete.Name);
						}
					});
			}
			catch (OperationCanceledException)
			{
				Logging.LogError($"DeleteService::Removing the Novu subscribers of deleted DepartmentId {departmentId} was cancelled; some of its {deletes.Count} subscribers may remain.");
				return;
			}

			if (failed.IsEmpty)
				Logging.LogInfo($"DeleteService::Removed the {deletes.Count} Novu subscribers of deleted DepartmentId {departmentId}.");
			else
				Logging.LogError($"DeleteService::{failed.Count} of the {deletes.Count} Novu subscribers of deleted DepartmentId {departmentId} could not be removed and may keep receiving its pushes: {string.Join(", ", failed.Take(20))}{(failed.Count > 20 ? ", ..." : "")}");
		}

		public async Task<DeletedDepartmentSweepResult> PurgeDeletedDepartmentLeftoversAsync(CancellationToken cancellationToken = default(CancellationToken))
		{
			var result = new DeletedDepartmentSweepResult();
			List<int> deleted;
			try
			{
				deleted = await _deleteRepository.GetDeletedDepartmentIdsWithLeftoversAsync(cancellationToken) ?? new List<int>();
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				result.Errors++;
				result.Message = "Deleted-department leftover discovery failed; it will be retried.";
				Logging.LogException(ex, "DeleteService::" + result.Message);
				return result;
			}

			result.DepartmentsFound = deleted.Count;
			foreach (var departmentId in deleted)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					// One transaction per department: a failure or a hold leaves the others to proceed.
					var outcome = await _deleteRepository.PurgeDeletedDepartmentLeftoversAsync(departmentId, cancellationToken);
					if (outcome == DeletedDepartmentPurgeOutcome.Purged)
					{
						result.DepartmentsPurged++;
						Logging.LogInfo($"DeleteService::Purged the leftover data of deleted DepartmentId {departmentId}.");
					}
					else
					{
						result.DepartmentsHeld++;
						Logging.LogInfo($"DeleteService::Leftover data of deleted DepartmentId {departmentId} kept this pass ({outcome}).");
					}
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					result.Errors++;
					Logging.LogException(ex, $"DeleteService::Purge of deleted DepartmentId {departmentId}'s leftover data failed; it will be retried.");
				}
			}

			result.Message = $"{result.DepartmentsFound} deleted department(s) with leftover data: {result.DepartmentsPurged} purged, {result.DepartmentsHeld} held, {result.Errors} error(s).";
			return result;
		}

		public async Task<DepartmentDeletionRecordsImpact> GetDepartmentDeletionRecordsImpactAsync(int departmentId)
		{
			var impact = new DepartmentDeletionRecordsImpact();
			if (_rmsCutovers != null)
				impact.HasRecords = await _rmsCutovers.GetByDepartmentIdAsync(departmentId) != null;
			if (_rmsLegalHolds != null)
				impact.ActiveLegalHolds = (await _rmsLegalHolds.GetActiveForDepartmentAsync(departmentId))?.Count() ?? 0;
			return impact;
		}

		private async Task SetTerminalQueueItemStateAsync(QueueItem item, string data, CancellationToken cancellationToken)
		{
			try
			{
				item.CompletedOn = DateTime.UtcNow;
				item.Data = data.Truncate(QueueItemDataMaxLength);
				await _queueService.UpdateQueueItem(item, cancellationToken);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"DeleteService::Failed to set terminal state on failed department deletion QueueItemId {item.QueueItemId}");
			}
		}

		private async Task SendDeleteDepartmentEmailToAllAdminsAsync(Department department, QueueItem item)
		{
			if (department == null || item == null)
				return;

			// Notify the managing member AND every department admin, deduped, so no single
			// person is the only one who knows a deletion is pending.
			var adminUserIds = new List<string>();

			if (!String.IsNullOrWhiteSpace(department.ManagingUserId))
				adminUserIds.Add(department.ManagingUserId);

			if (department.AdminUsers != null)
				adminUserIds.AddRange(department.AdminUsers);

			foreach (var adminUserId in adminUserIds.Distinct())
			{
				try
				{
					var adminUserProfile = await _userProfileService.GetProfileByUserIdAsync(adminUserId);

					if (adminUserProfile?.User == null || String.IsNullOrWhiteSpace(adminUserProfile.User.Email))
						continue;

					await _emailService.SendDeleteDepartmentEmail(adminUserProfile.User.Email, adminUserProfile.FullName.AsFirstNameLastName, item);
				}
				catch (Exception ex)
				{
					// A single bad recipient must not block notifications to the remaining admins.
					Logging.LogException(ex, $"DeleteService::Failed to send department deletion email to UserId {adminUserId} for DepartmentId {item.SourceId}");
				}
			}
		}

		private async Task WriteDepartmentDeletionExecutedAuditLogAsync(QueueItem item, int departmentId, CancellationToken cancellationToken)
		{
			try
			{
				var auditLog = new AuditLog();
				auditLog.DepartmentId = departmentId;
				auditLog.UserId = item.QueuedByUserId;
				auditLog.LogType = (int)AuditLogTypes.DeleteDepartmentRequestExecuted;
				auditLog.Message = $"The system executed the pending department deletion request for department id {item.SourceId}";
				auditLog.Data = $"QueueItemId: {item.QueueItemId}; RequestedByUserId: {item.QueuedByUserId}; QueuedOn (UTC): {item.QueuedOn:u}; ScheduledFor (UTC): {item.ToBeCompletedOn:u}; RemindersSent: {item.ReminderCount}";
				auditLog.Successful = true;
				auditLog.IpAddress = null;
				auditLog.UserAgent = null;
				auditLog.ServerName = Environment.MachineName;
				auditLog.LoggedOn = DateTime.UtcNow;

				await _auditLogsRepository.SaveOrUpdateAsync(auditLog, cancellationToken);
			}
			catch (Exception ex)
			{
				// Auditing must never block the deletion itself.
				Logging.LogException(ex, $"DeleteService::Failed to write department deletion executed audit log for DepartmentId {item.SourceId}");
			}
		}
	}
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Resgrid.Model.Events;
using Resgrid.Model.Repositories;
using KellermanSoftware.CompareNetObjects;
using Resgrid.Model.Identity;

namespace Resgrid.Workers.Framework.Logic
{
	public class AuditQueueLogic
	{
		public static async Task<bool> ProcessAuditQueueItem(AuditEvent auditEvent, CancellationToken cancellationToken = default(CancellationToken))
		{
			bool success = true;

			if (auditEvent != null)
			{
				try
				{
					// Own scope per message: root-scope services would share the process-wide root unit of work.
					using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
					var auditLogsRepository = scope.Resolve<IAuditLogsRepository>();
					var userProfileService = scope.Resolve<IUserProfileService>();
					var auditService = scope.Resolve<IAuditService>();

					var auditLog = await BuildAuditLogAsync(auditEvent, userProfileService, auditService);
					await auditLogsRepository.SaveOrUpdateAsync(auditLog, cancellationToken);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			return success;
		}

		/// <summary>
		/// Turns an audit event into the row the worker saves: who did what (Message) and the change detail
		/// (Data) for its type. Kept apart from the save so the wording can be tested without the container.
		/// </summary>
		public static async Task<AuditLog> BuildAuditLogAsync(AuditEvent auditEvent, IUserProfileService userProfileService, IAuditService auditService)
		{
			var profile = await userProfileService.GetProfileByUserIdAsync(auditEvent.UserId);
			var actorName = GetActorName(auditEvent.UserId, profile);

			var auditLog = new AuditLog();
			auditLog.DepartmentId = auditEvent.DepartmentId;
			auditLog.UserId = auditEvent.UserId;
			auditLog.LogType = (int)auditEvent.Type;
			auditLog.IpAddress = auditEvent.IpAddress;
			auditLog.UserAgent = auditEvent.UserAgent;
			auditLog.ServerName = auditEvent.ServerName;
			auditLog.Successful = auditEvent.Successful;
			// The subject of the action, so a privileged event can be found by who it was done to
			// and not only by who did it. Null for events that act on the department as a whole.
			auditLog.ObjectId = auditEvent.TargetUserId;

			switch (auditEvent.Type)
			{
				case AuditLogTypes.PasswordResetByAdministrator:
					var passwordResetTarget = String.IsNullOrWhiteSpace(auditEvent.TargetUserId)
						? null
						: await userProfileService.GetProfileByUserIdAsync(auditEvent.TargetUserId);
					auditLog.Message = passwordResetTarget == null
						? $"{actorName} performed a privileged password reset action"
						: $"{actorName} performed a privileged password reset action on {passwordResetTarget.FullName.AsFirstNameLastName}";
					auditLog.Data = String.IsNullOrWhiteSpace(auditEvent.After) ? "No Data" : auditEvent.After;
					break;
				case AuditLogTypes.DepartmentSettingsChanged:
					auditLog.Message = string.Format("{0} updated the department settings", actorName);
					// Several screens share this type and none but the Settings page sends a Department: the
					// Profile page sends a profile snapshot, Records a settings model or a cutover with no Before.
					auditLog.Data = GetSettingsChangedAuditData(auditEvent.Before, auditEvent.After);
					break;
				case AuditLogTypes.UserAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var userAddedIdentityUser = JsonConvert.DeserializeObject<IdentityUser>(auditEvent.After);
						var newProfile = await userProfileService.GetProfileByUserIdAsync(userAddedIdentityUser.UserId);
						auditLog.Message = newProfile == null
							? $"{actorName} added a new user"
							: string.Format("{0} added new user {1}", actorName, newProfile.FullName.AsFirstNameLastName);

						auditLog.Data = $"New UserId: {userAddedIdentityUser.UserId}";
					}

					break;
				case AuditLogTypes.UserRemoved:

					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var userRemovedIdentityUser = JsonConvert.DeserializeObject<UserProfile>(auditEvent.Before);
						auditLog.Message = $"{actorName} removed user {userRemovedIdentityUser.FullName.AsFirstNameLastName}";
						auditLog.Data = "No Data";
					}

					break;
				case AuditLogTypes.GroupAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var groupAddedGroup = JsonConvert.DeserializeObject<DepartmentGroup>(auditEvent.After);
						if (groupAddedGroup.Type.HasValue && groupAddedGroup.Type.Value == (int)DepartmentGroupTypes.Station)
							auditLog.Message = $"{actorName} added station group {groupAddedGroup.Name}";
						else
							auditLog.Message = $"{actorName} added organizational group {groupAddedGroup.Name}";

						auditLog.Data = $"GroupId: {groupAddedGroup.DepartmentGroupId}";
					}

					break;
				case AuditLogTypes.GroupRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var groupRemovedGroup = JsonConvert.DeserializeObject<DepartmentGroup>(auditEvent.Before);
						auditLog.Message = string.Format("{0} removed group {1}", actorName, groupRemovedGroup.Name);
						auditLog.Data = "No Data";
					}

					break;
				case AuditLogTypes.GroupChanged:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before) && !String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var groupUpdatedBeforeGroup = JsonConvert.DeserializeObject<DepartmentGroup>(auditEvent.Before);
						var groupUpdatedAfterGroup = JsonConvert.DeserializeObject<DepartmentGroup>(auditEvent.After);

						auditLog.Message = $"{actorName} updated group {groupUpdatedAfterGroup.Name}";
						var compareLogicGroup = new CompareLogic();

						ComparisonResult resultGroup = compareLogicGroup.Compare(groupUpdatedBeforeGroup, groupUpdatedAfterGroup);
						auditLog.Data = resultGroup.DifferencesString;
					}

					break;
				case AuditLogTypes.UnitAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var unitedAddedUnit = JsonConvert.DeserializeObject<Unit>(auditEvent.After);
						auditLog.Message = string.Format("{0} added unit {1}", actorName, unitedAddedUnit.Name);
						auditLog.Data = $"UnitId: {unitedAddedUnit.UnitId}";
					}

					break;
				case AuditLogTypes.UnitRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var unitedRemovedUnit = JsonConvert.DeserializeObject<Unit>(auditEvent.Before);
						auditLog.Message = $"{actorName} removed unit {unitedRemovedUnit.Name}";
						auditLog.Data = "No Data";
					}

					break;
				case AuditLogTypes.UnitChanged:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before) && !String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var unitUpdatedBeforeUnit = JsonConvert.DeserializeObject<Unit>(auditEvent.Before);
						var unitUpdatedAfterUnit = JsonConvert.DeserializeObject<Unit>(auditEvent.After);

						auditLog.Message = $"{actorName} updated unit {unitUpdatedAfterUnit.Name}";

						var compareLogicUnit = new CompareLogic();
						ComparisonResult resultUnit = compareLogicUnit.Compare(unitUpdatedBeforeUnit, unitUpdatedAfterUnit);
						auditLog.Data = resultUnit.DifferencesString;
					}

					break;
				case AuditLogTypes.ProfileUpdated:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before) && !String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var profileUpdatedBeforeProfile = JsonConvert.DeserializeObject<UserProfile>(auditEvent.Before);
						var profileUpdatedAfterProfile = JsonConvert.DeserializeObject<UserProfile>(auditEvent.After);

						auditLog.Message = $"{actorName} updated the profile for {profileUpdatedBeforeProfile.FullName.AsFirstNameLastName}";

						var compareLogicProfile = new CompareLogic();
						ComparisonResult resultProfile = compareLogicProfile.Compare(profileUpdatedBeforeProfile, profileUpdatedAfterProfile);
						auditLog.Data = resultProfile.DifferencesString;
					}

					break;
				case AuditLogTypes.PermissionsChanged:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before) && !String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var updatePermissionBefore = JsonConvert.DeserializeObject<Permission>(auditEvent.Before);
						var updatePermissionAfter = JsonConvert.DeserializeObject<Permission>(auditEvent.After);

						auditLog.Message = $"{actorName} updated the department permissions";

						var compareLogicProfile = new CompareLogic();
						ComparisonResult resultProfile = compareLogicProfile.Compare(updatePermissionBefore, updatePermissionAfter);
						auditLog.Data = resultProfile.DifferencesString;
					}

					break;
				case AuditLogTypes.SubscriptionUpdated:
					auditLog.Message =
						$"{actorName} changed (upgrade or downgrade) the active subscription of department id {auditEvent.DepartmentId}";
					auditLog.Data = "No Data";
					break;
				case AuditLogTypes.SubscriptionBillingInfoUpdated:
					auditLog.Message = $"{actorName} updated the subscription billing information for department id {auditEvent.DepartmentId}";
					auditLog.Data = "No Data";
					break;
				case AuditLogTypes.SubscriptionCancelled:
					auditLog.Message = $"{actorName} canceled the active subscription of department id {auditEvent.DepartmentId}";
					auditLog.Data = "No Data";
					break;
				case AuditLogTypes.SubscriptionCreated:
					auditLog.Message = $"{actorName} created a new active subscription for department id {auditEvent.DepartmentId}";
					auditLog.Data = "No Data";
					break;
				case AuditLogTypes.UserAccountDeleted:
					auditLog.Message = $"{actorName} has deleted their own account";

					auditLog.Data = "No Data";
					break;
				case AuditLogTypes.DeleteDepartmentRequested:
					auditLog.Message = $"{actorName} has requested that the Resgrid department be deleted";
					auditLog.Data = GetDepartmentDeletionQueueItemAuditData(auditEvent.After, false);
					break;
				case AuditLogTypes.DeleteDepartmentRequestedCancelled:
					auditLog.Message = $"{actorName} canceled the pending department deletion request";
					auditLog.Data = GetDepartmentDeletionQueueItemAuditData(auditEvent.Before, true);
					break;
				case AuditLogTypes.CallReactivated:
					auditLog.Message = $"{actorName} reactivated call";

					auditLog.Data = "No Data";
					break;
				case AuditLogTypes.AddonSubscriptionModified:
					auditLog.Message = $"{actorName} updated the addon subscription for department id {auditEvent.DepartmentId}";
					auditLog.Data = "No Data";
					break;
				case AuditLogTypes.DeleteStaticShift:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var deleteStaticShiftBefore = JsonConvert.DeserializeObject<Workshift>(auditEvent.Before);

						auditLog.Message = $"{actorName} deleted the static shift {deleteStaticShiftBefore.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} deleted a static shift.";
					}
					auditLog.Data = "No Data";
					break;
				case AuditLogTypes.UpdateStaticShift:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before) && !String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var updateStaticShiftBefore = JsonConvert.DeserializeObject<Workshift>(auditEvent.Before);
						var updateStaticShiftAfter = JsonConvert.DeserializeObject<Workshift>(auditEvent.After);

						auditLog.Message = $"{actorName} updated the static shift {updateStaticShiftBefore.Name}";

						var compareLogicProfile = new CompareLogic();
						ComparisonResult resultProfile = compareLogicProfile.Compare(updateStaticShiftBefore, updateStaticShiftAfter);
						auditLog.Data = resultProfile.DifferencesString;
					}
					else
					{
						auditLog.Message = $"{actorName} updated the static shift";
					}
					break;
				case AuditLogTypes.CustomStatusAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var customStateAddedAfter = JsonConvert.DeserializeObject<CustomState>(auditEvent.After);

						auditLog.Message = $"{actorName} added a new Custom Status {customStateAddedAfter.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a new Custom Status.";
					}
					auditLog.Data = "No Data";
					break;
				case AuditLogTypes.CustomStatusRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var customStateRemovedBefore = JsonConvert.DeserializeObject<CustomState>(auditEvent.Before);

						auditLog.Message = $"{actorName} removed a Custom Status {customStateRemovedBefore.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} removed a Custom Status.";
					}
					auditLog.Data = "No Data";
					break;
				case AuditLogTypes.CustomStatusUpdated:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before) && !String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var updateCustomStatusBefore = JsonConvert.DeserializeObject<CustomState>(auditEvent.Before);
						var updateCustomStatusAfter = JsonConvert.DeserializeObject<CustomState>(auditEvent.After);

						auditLog.Message = $"{actorName} updated the Custom Status {updateCustomStatusBefore.Name}";

						var compareLogicProfile = new CompareLogic();
						ComparisonResult resultProfile = compareLogicProfile.Compare(updateCustomStatusBefore, updateCustomStatusAfter);
						auditLog.Data = resultProfile.DifferencesString;
					}
					else
					{
						auditLog.Message = $"{actorName} updated a Custom Status.";
					}
					break;
				case AuditLogTypes.CustomStatusDetailUpdated:
					auditLog.Message = $"{actorName} updated a Custom Status Detail.";
					break;
				case AuditLogTypes.CallTypeAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var callTypeAddedAfter = JsonConvert.DeserializeObject<CallType>(auditEvent.After);

						auditLog.Message = $"{actorName} added Call Type {callTypeAddedAfter.Type}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a Call Type.";
					}
					break;
				case AuditLogTypes.CallTypeEdited:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var callTypeAddedBefore = JsonConvert.DeserializeObject<CallType>(auditEvent.Before);

						auditLog.Message = $"{actorName} edited Call Type {callTypeAddedBefore.Type}";
					}
					else
					{
						auditLog.Message = $"{actorName} edited a Call Type.";
					}
					break;
				case AuditLogTypes.CallTypeRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var callTypeAddedBefore = JsonConvert.DeserializeObject<CallType>(auditEvent.Before);

						auditLog.Message = $"{actorName} removed Call Type {callTypeAddedBefore.Type}";
					}
					else
					{
						auditLog.Message = $"{actorName} removed a Call Type.";
					}
					break;
				case AuditLogTypes.CallPriorityAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var callPriorityAddedAfter = JsonConvert.DeserializeObject<DepartmentCallPriority>(auditEvent.After);

						auditLog.Message = $"{actorName} added Call Priority {callPriorityAddedAfter.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a Call Priority.";
					}
					break;
				case AuditLogTypes.CallPriorityEdited:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var callPriorityEditedBefore = JsonConvert.DeserializeObject<DepartmentCallPriority>(auditEvent.Before);

						auditLog.Message = $"{actorName} edited Call Priority {callPriorityEditedBefore.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} edited a Call Priority.";
					}
					break;
				case AuditLogTypes.CallPriorityRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var callPriorityDeletedBefore = JsonConvert.DeserializeObject<DepartmentCallPriority>(auditEvent.Before);

						auditLog.Message = $"{actorName} removed Call Priority {callPriorityDeletedBefore.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} removed a Call Priority.";
					}
					break;
				case AuditLogTypes.UnitTypeAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var unitTypeAddedAfter = JsonConvert.DeserializeObject<UnitType>(auditEvent.After);

						auditLog.Message = $"{actorName} added Unit Type {unitTypeAddedAfter.Type}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a Unit Type.";
					}
					break;
				case AuditLogTypes.UnitTypeEdited:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var unitTypeEditedBerfore = JsonConvert.DeserializeObject<UnitType>(auditEvent.Before);

						auditLog.Message = $"{actorName} edited Unit Type {unitTypeEditedBerfore.Type}";
					}
					else
					{
						auditLog.Message = $"{actorName} edited a Unit Type.";
					}
					break;
				case AuditLogTypes.UnitTypeRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var unitTypeRemovedBerfore = JsonConvert.DeserializeObject<UnitType>(auditEvent.Before);

						auditLog.Message = $"{actorName} removed Unit Type {unitTypeRemovedBerfore.Type}";
					}
					else
					{
						auditLog.Message = $"{actorName} removed a Unit Type.";
					}
					break;
				case AuditLogTypes.CertificationTypeAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var certificationAddedAfter = JsonConvert.DeserializeObject<DepartmentCertificationType>(auditEvent.After);

						auditLog.Message = $"{actorName} added Certification Type {certificationAddedAfter.Type}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a Certification Type.";
					}
					break;
				case AuditLogTypes.CertificationTypeEdited:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var certificationEditedBefore = JsonConvert.DeserializeObject<DepartmentCertificationType>(auditEvent.Before);

						auditLog.Message = $"{actorName} edited Certification Type {certificationEditedBefore.Type}";
					}
					else
					{
						auditLog.Message = $"{actorName} edited a Certification Type.";
					}
					break;
				case AuditLogTypes.CertificationTypeRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var certificationRemovedBefore = JsonConvert.DeserializeObject<DepartmentCertificationType>(auditEvent.Before);

						auditLog.Message = $"{actorName} removed Certification Type {certificationRemovedBefore.Type}";
					}
					else
					{
						auditLog.Message = $"{actorName} removed a Certification Type.";
					}
					break;
				case AuditLogTypes.DocumentCategoryAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var documentCategoryAddedAfter = JsonConvert.DeserializeObject<DocumentCategory>(auditEvent.After);

						auditLog.Message = $"{actorName} added Document Category {documentCategoryAddedAfter.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a Document Category.";
					}
					break;
				case AuditLogTypes.DocumentCategoryEdited:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var documentCategoryEditedBefore = JsonConvert.DeserializeObject<DocumentCategory>(auditEvent.Before);

						auditLog.Message = $"{actorName} edited Document Category {documentCategoryEditedBefore.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} edited a Document Category.";
					}
					break;
				case AuditLogTypes.DocumentCategoryRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var documentCategoryRemovedBefore = JsonConvert.DeserializeObject<DocumentCategory>(auditEvent.Before);

						auditLog.Message = $"{actorName} removed Document Category {documentCategoryRemovedBefore.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} removed a Document Category.";
					}
					break;
				case AuditLogTypes.DocumentAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var documentAddedAfter = JsonConvert.DeserializeObject<Document>(auditEvent.After);

						auditLog.Message = $"{actorName} added Document {documentAddedAfter.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a Document.";
					}
					break;
				case AuditLogTypes.DocumentEdited:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						auditLog.Message = $"{actorName} edited Document {auditEvent.Before}";
					}
					else
					{
						auditLog.Message = $"{actorName} edited a Document.";
					}
					break;
				case AuditLogTypes.DocumentRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						auditLog.Message = $"{actorName} removed Document {auditEvent.Before}";
					}
					else
					{
						auditLog.Message = $"{actorName} removed a Document.";
					}
					break;
				case AuditLogTypes.NoteCategoryAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var noteCategoryAddedAfter = JsonConvert.DeserializeObject<NoteCategory>(auditEvent.After);

						auditLog.Message = $"{actorName} added Note Category {noteCategoryAddedAfter.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a Note Category.";
					}
					break;
				case AuditLogTypes.NoteCategoryEdited:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var noteCategoryEditedBefore = JsonConvert.DeserializeObject<NoteCategory>(auditEvent.Before);

						auditLog.Message = $"{actorName} edited Note Category {noteCategoryEditedBefore.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} edited a Note Category.";
					}
					break;
				case AuditLogTypes.NoteCategoryRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var noteCategoryRemovedBefore = JsonConvert.DeserializeObject<NoteCategory>(auditEvent.Before);

						auditLog.Message = $"{actorName} removed Note Category {noteCategoryRemovedBefore.Name}";
					}
					else
					{
						auditLog.Message = $"{actorName} removed a Note Category.";
					}
					break;
				case AuditLogTypes.NoteAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var noteAddedBefore = JsonConvert.DeserializeObject<Note>(auditEvent.Before);

						auditLog.Message = $"{actorName} added Note {noteAddedBefore.Title}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a Note.";
					}
					break;
				case AuditLogTypes.NoteEdited:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var noteEditedBefore = JsonConvert.DeserializeObject<Note>(auditEvent.Before);

						auditLog.Message = $"{actorName} edited Note {noteEditedBefore.Title}";
					}
					else
					{
						auditLog.Message = $"{actorName} edited a Note.";
					}
					break;
				case AuditLogTypes.NoteRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var noteRemovedBefore = JsonConvert.DeserializeObject<Note>(auditEvent.Before);

						auditLog.Message = $"{actorName} removed Note {noteRemovedBefore.Title}";
					}
					else
					{
						auditLog.Message = $"{actorName} removed a Note.";
					}
					break;

				case AuditLogTypes.WorkflowAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var wfAdded = JsonConvert.DeserializeObject<dynamic>(auditEvent.After);
						auditLog.Message = $"{actorName} created Workflow {wfAdded?.Name}";
						auditLog.Data = $"WorkflowId: {wfAdded?.WorkflowId}";
					}
					else
					{
						auditLog.Message = $"{actorName} created a Workflow.";
					}
					break;

				case AuditLogTypes.WorkflowEdited:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var wfEdited = JsonConvert.DeserializeObject<dynamic>(auditEvent.After);
						auditLog.Message = $"{actorName} updated Workflow {wfEdited?.Name}";
						auditLog.Data = $"WorkflowId: {wfEdited?.WorkflowId}";
					}
					else
					{
						auditLog.Message = $"{actorName} updated a Workflow.";
					}
					break;

				case AuditLogTypes.WorkflowDeleted:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var wfDeleted = JsonConvert.DeserializeObject<dynamic>(auditEvent.Before);
						auditLog.Message = $"{actorName} deleted Workflow {wfDeleted?.Name}";
						auditLog.Data = $"WorkflowId: {wfDeleted?.WorkflowId}";
					}
					else
					{
						auditLog.Message = $"{actorName} deleted a Workflow.";
					}
					break;

				case AuditLogTypes.WorkflowStepAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var stepAdded = JsonConvert.DeserializeObject<dynamic>(auditEvent.After);
						auditLog.Message = $"{actorName} added a step to Workflow {stepAdded?.WorkflowId}";
						auditLog.Data = $"WorkflowStepId: {stepAdded?.WorkflowStepId}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a Workflow Step.";
					}
					break;

				case AuditLogTypes.WorkflowStepEdited:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var stepEdited = JsonConvert.DeserializeObject<dynamic>(auditEvent.After);
						auditLog.Message = $"{actorName} updated a step in Workflow {stepEdited?.WorkflowId}";
						auditLog.Data = $"WorkflowStepId: {stepEdited?.WorkflowStepId}";
					}
					else
					{
						auditLog.Message = $"{actorName} updated a Workflow Step.";
					}
					break;

				case AuditLogTypes.WorkflowStepDeleted:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var stepDeleted = JsonConvert.DeserializeObject<dynamic>(auditEvent.Before);
						auditLog.Message = $"{actorName} deleted Workflow Step {stepDeleted?.WorkflowStepId}";
						auditLog.Data = $"WorkflowStepId: {stepDeleted?.WorkflowStepId}";
					}
					else
					{
						auditLog.Message = $"{actorName} deleted a Workflow Step.";
					}
					break;

				// NOTE: Credential audit cases intentionally do not log Before/After data to prevent sensitive info being stored.
				case AuditLogTypes.WorkflowCredentialAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var credAdded = JsonConvert.DeserializeObject<dynamic>(auditEvent.After);
						auditLog.Message = $"{actorName} added Workflow Credential {credAdded?.Name}";
						auditLog.Data = $"WorkflowCredentialId: {credAdded?.WorkflowCredentialId}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a Workflow Credential.";
					}
					break;

				case AuditLogTypes.WorkflowCredentialEdited:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var credEdited = JsonConvert.DeserializeObject<dynamic>(auditEvent.After);
						auditLog.Message = $"{actorName} updated Workflow Credential {credEdited?.Name}";
						auditLog.Data = $"WorkflowCredentialId: {credEdited?.WorkflowCredentialId}";
					}
					else
					{
						auditLog.Message = $"{actorName} updated a Workflow Credential.";
					}
					break;

				case AuditLogTypes.WorkflowCredentialDeleted:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var credDeleted = JsonConvert.DeserializeObject<dynamic>(auditEvent.Before);
						auditLog.Message = $"{actorName} deleted Workflow Credential {credDeleted?.Name}";
						auditLog.Data = $"WorkflowCredentialId: {credDeleted?.WorkflowCredentialId}";
					}
					else
					{
						auditLog.Message = $"{actorName} deleted a Workflow Credential.";
					}
					break;

				// ── User Defined Fields ───────────────────────────────────────────────
				case AuditLogTypes.UdfDefinitionCreated:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var udfDefCreated = JsonConvert.DeserializeObject<dynamic>(auditEvent.After);
						auditLog.Message = $"{actorName} created UDF Definition v{udfDefCreated?.Version} for entity type {udfDefCreated?.EntityType}";
						auditLog.Data = $"UdfDefinitionId: {udfDefCreated?.UdfDefinitionId}";
					}
					else
					{
						auditLog.Message = $"{actorName} created a UDF Definition.";
					}
					break;

				case AuditLogTypes.UdfDefinitionUpdated:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var udfDefUpdated = JsonConvert.DeserializeObject<dynamic>(auditEvent.After);
						auditLog.Message = $"{actorName} updated UDF Definition — new version v{udfDefUpdated?.Version} for entity type {udfDefUpdated?.EntityType}";
						auditLog.Data = $"UdfDefinitionId: {udfDefUpdated?.UdfDefinitionId}";
					}
					else
					{
						auditLog.Message = $"{actorName} updated a UDF Definition.";
					}
					break;

				case AuditLogTypes.UdfDefinitionDeleted:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var udfDefDeleted = JsonConvert.DeserializeObject<dynamic>(auditEvent.Before);
						auditLog.Message = $"{actorName} deleted UDF Definition v{udfDefDeleted?.Version} for entity type {udfDefDeleted?.EntityType}";
						auditLog.Data = $"UdfDefinitionId: {udfDefDeleted?.UdfDefinitionId}";
					}
					else
					{
						auditLog.Message = $"{actorName} deleted a UDF Definition.";
					}
					break;

				case AuditLogTypes.UdfFieldAdded:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var udfFieldAdded = JsonConvert.DeserializeObject<dynamic>(auditEvent.After);
						auditLog.Message = $"{actorName} added UDF field '{udfFieldAdded?.Label}' to definition {udfFieldAdded?.UdfDefinitionId}";
						auditLog.Data = $"UdfFieldId: {udfFieldAdded?.UdfFieldId}";
					}
					else
					{
						auditLog.Message = $"{actorName} added a UDF field.";
					}
					break;

				case AuditLogTypes.UdfFieldUpdated:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var udfFieldUpdated = JsonConvert.DeserializeObject<dynamic>(auditEvent.After);
						auditLog.Message = $"{actorName} updated UDF field '{udfFieldUpdated?.Label}'";
						auditLog.Data = $"UdfFieldId: {udfFieldUpdated?.UdfFieldId}";
					}
					else
					{
						auditLog.Message = $"{actorName} updated a UDF field.";
					}
					break;

				case AuditLogTypes.UdfFieldRemoved:
					if (!String.IsNullOrWhiteSpace(auditEvent.Before))
					{
						var udfFieldRemoved = JsonConvert.DeserializeObject<dynamic>(auditEvent.Before);
						auditLog.Message = $"{actorName} removed UDF field '{udfFieldRemoved?.Label}' from definition {udfFieldRemoved?.UdfDefinitionId}";
						auditLog.Data = $"UdfFieldId: {udfFieldRemoved?.UdfFieldId}";
					}
					else
					{
						auditLog.Message = $"{actorName} removed a UDF field.";
					}
					break;

				case AuditLogTypes.RecurringCallCreated:
				case AuditLogTypes.RecurringCallUpdated:
				case AuditLogTypes.RecurringCallPaused:
				case AuditLogTypes.RecurringCallResumed:
				case AuditLogTypes.RecurringCallDeleted:
				case AuditLogTypes.RecurringCallOccurrenceSkipped:
				case AuditLogTypes.RecurringCallOccurrenceRestored:
				case AuditLogTypes.RecurringCallOccurrenceCreated:
				case AuditLogTypes.RecurringCallAlertAcknowledged:
				case AuditLogTypes.RecurringCallAlertDismissed:
					auditLog.Message = GetRecurringCallAuditMessage(auditEvent, actorName);
					auditLog.Data = auditEvent.Type == AuditLogTypes.RecurringCallUpdated
						? GetRecurringCallUpdatedAuditData(auditEvent)
						: GetRecurringCallAuditData(auditEvent);
					break;

				case AuditLogTypes.UdfFieldValueSaved:
					if (!String.IsNullOrWhiteSpace(auditEvent.After))
					{
						var udfValueSaved = JsonConvert.DeserializeObject<dynamic>(auditEvent.After);
						auditLog.Message = $"{actorName} saved UDF values for {udfValueSaved?.EntityType} entity {udfValueSaved?.EntityId}";
						auditLog.Data = $"UdfDefinitionId: {udfValueSaved?.UdfDefinitionId}, EntityId: {udfValueSaved?.EntityId}";
					}
					else
					{
						auditLog.Message = $"{actorName} saved UDF field values.";
					}
					break;

				// Workforce Pro add-on (shifts plan §12.3 "Fix now"): these rows used to save "No Data". Seats carry the member in
				// TargetUserId (ObjectId); packs and state changes concern the department. Counts, packs, states and dates only.
				case AuditLogTypes.WorkforceProSeatsChanged:
					auditLog.Message = await GetWorkforceProSeatAuditMessageAsync(auditEvent, actorName, userProfileService);
					auditLog.Data = GetSnapshotAuditData(auditEvent, "userId");
					break;
				case AuditLogTypes.WorkforceProPacksChanged:
					auditLog.Message = GetWorkforceProPacksAuditMessage(auditEvent, actorName);
					auditLog.Data = GetSettingsChangedAuditData(auditEvent.Before, auditEvent.After);
					break;
				case AuditLogTypes.WorkforceProStateChanged:
					auditLog.Message = $"{actorName} changed the Workforce Pro add-on state";
					auditLog.Data = GetSettingsChangedAuditData(auditEvent.Before, auditEvent.After);
					break;

				// Workforce Pro SM10 tasks. DepartmentTasksService writes these rows itself; a sender that queues one instead still keeps its
				// ids, states and audience (never a task's description, notes or comments, which its snapshots leave out).
				case AuditLogTypes.DepartmentTaskCategoryChanged:
				case AuditLogTypes.DepartmentTaskReassigned:
				case AuditLogTypes.DepartmentTaskCancelledByManager:
				case AuditLogTypes.DepartmentTaskReopened:
				// Workforce Pro SM11 supervisor review: ids, states and counts; the review comment is ADP-sealed on ChecklistReviewActions
				// and never part of the event.
				case AuditLogTypes.ChecklistReviewPolicyChanged:
				case AuditLogTypes.ChecklistReviewApproved:
				case AuditLogTypes.ChecklistReviewReturned:
				case AuditLogTypes.ChecklistReviewsBatchAcknowledged:
				// Workforce Pro SM10b recurrences and promotion, SM12 shift-log schedules, finalize, reopen and review: ids, windows and states only.
				case AuditLogTypes.DepartmentTaskRecurrenceChanged:
				case AuditLogTypes.DepartmentTaskPromoted:
				case AuditLogTypes.ShiftLogAnchorChanged:
				case AuditLogTypes.ShiftLogFinalized:
				case AuditLogTypes.ShiftLogReopened:
				case AuditLogTypes.ShiftLogReviewed:
				// Public Conditions page (lifeguard use case G1): board settings and station list; the link token is never part of the event.
				case AuditLogTypes.PublicConditionsBoardChanged:
				// Workforce Pro SM7 time and pay. WorkforcePayService writes these rows itself (ids, states, hours and flags; never rates, amounts
				// or notes); a sender that queues one instead keeps its Before/After here.
				case AuditLogTypes.WorkforcePaySetupChanged:
				case AuditLogTypes.WorkforceMemberPayChanged:
				case AuditLogTypes.WorkforceTimecardDecided:
				case AuditLogTypes.WorkforceTimePunchCorrected:
				case AuditLogTypes.WorkforceAccrualAdjusted:
				case AuditLogTypes.WorkforcePayrollExported:
				case AuditLogTypes.WorkforcePayCodeChanged:
				case AuditLogTypes.WorkforcePayPeriodChanged:
				case AuditLogTypes.WorkforceWorkPeriodChanged:
				case AuditLogTypes.WorkforceTimecardLineEdited:
				case AuditLogTypes.WorkforceTimecardApproved:
				case AuditLogTypes.WorkforceTimecardReturned:
				case AuditLogTypes.WorkforceTimecardLocked:
				case AuditLogTypes.WorkforceTimecardReopened:
				case AuditLogTypes.WorkforceAccrualProfileChanged:
				case AuditLogTypes.WorkforceAccrualPayoutPosted:
				case AuditLogTypes.WorkforceOpeningBalancesImported:
				case AuditLogTypes.WorkforcePayrollExportProfileChanged:
				case AuditLogTypes.WorkforcePayrollExportDownloaded:
				// Workforce Pro SM8 bids and seniority. ShiftBidService writes these rows itself (seniority, rank, tie-break and round setup
				// edits as Before/After; pause, resume, openings, closings and manager overrides as ids, states, counts and action names; never
				// free text); a sender that queues one instead keeps its Before/After here.
				case AuditLogTypes.WorkforceSeniorityChanged:
				case AuditLogTypes.WorkforceBidRoundChanged:
				case AuditLogTypes.WorkforceBidRoundOpened:
				case AuditLogTypes.WorkforceBidRoundClosed:
				case AuditLogTypes.WorkforceBidPickOverridden:
				// Shifts SM9 segment packs and Workforce Pro SM9 labor analytics: settings and ids only (never amounts, notes or reasons).
				case AuditLogTypes.ActivityPointsProgramChanged:
				case AuditLogTypes.ActivityPointsManualCredit:
				case AuditLogTypes.ActivityPointsCorrectionDecided:
				case AuditLogTypes.ShiftPackSettingsChanged:
				case AuditLogTypes.LaborBudgetChanged:
				case AuditLogTypes.LaborReportExported:
				case AuditLogTypes.LaborFundingSourceChanged:
				case AuditLogTypes.LaborFundingTagsChanged:
				case AuditLogTypes.LaborSavedReportChanged:
					auditLog.Data = GetSettingsChangedAuditData(auditEvent.Before, auditEvent.After);
					break;

				// Shifts SM4 time off: a type, or a policy with its blackouts (settings only). The diff drops the unchanged id, so the row is
				// led by it and a reviewer can tell which type or policy changed.
				case AuditLogTypes.TimeOffTypeChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "TimeOffTypeId");
					break;
				case AuditLogTypes.TimeOffPolicyChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "TimeOffPolicyId");
					break;

				// Shifts SM4 trade ledger: the sender's record is the new ledger row (ids, kind, members, hours, reason code; no free text) or the
				// department trade rules. The member who owes becomes the row's subject for a ledger row.
				case AuditLogTypes.ShiftTradeLedgerAdjusted:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "ShiftTradeLedgerEntryId");
					if (String.IsNullOrWhiteSpace(auditLog.ObjectId))
						auditLog.ObjectId = SnapshotValue(auditEvent, "OwedByUserId");
					break;
				case AuditLogTypes.ShiftTradeRulesChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "ShiftTradePolicyId");
					break;

				// Shifts SM1: the sender's record is the shift's times (ids, start minute, length, the apply-to-started-days choice) or the
				// department roster options (flags only).
				case AuditLogTypes.ShiftTimesChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "ShiftId");
					break;
				case AuditLogTypes.ShiftRosterPolicyChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "DepartmentId");
					break;

				// Shifts SM3: the sender's record is the pattern, the shift's rotation binding (with days added, removed and kept), the day
				// exception, the relief rule with its member groups (or one relief day), the position or the coverage row. Operational data only.
				case AuditLogTypes.ShiftPatternChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "RotationPatternId");
					break;
				case AuditLogTypes.ShiftPatternRegenerated:
				case AuditLogTypes.ShiftDayExceptionChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "ShiftId");
					break;
				case AuditLogTypes.ReliefRuleChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "ReliefRuleId");
					break;
				case AuditLogTypes.ShiftPositionChanged:
				case AuditLogTypes.SeatQualificationModeChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "ShiftPositionId");
					break;
				case AuditLogTypes.RoleCoverageChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "PersonnelRoleCoverageId");
					break;
				// The override row (day, position, member); IP, user agent and server come from the request (the sender fills them) and
				// TargetUserId is the member seated (ObjectId above). Removal is the same type with After null.
				case AuditLogTypes.SeatQualificationOverridden:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "ShiftSeatOverrideId");
					if (String.IsNullOrWhiteSpace(auditLog.ObjectId))
						auditLog.ObjectId = SnapshotValue(auditEvent, "UserId");
					break;

				// Shifts SM4 (§12.3): the sender's record is the labor class, availability window, segment adjustment, rule set (with its
				// rules), override (never the reason) or opt-out. Operational data only.
				case AuditLogTypes.MemberLaborClassChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "MemberLaborClassId");
					break;
				case AuditLogTypes.AvailabilitySetBySupervisor:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "MemberAvailabilityId");
					break;
				case AuditLogTypes.ShiftSegmentAdjusted:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "ShiftSegmentAdjustmentId");
					break;
				case AuditLogTypes.LaborRuleSetActivated:
				case AuditLogTypes.LaborRuleSetChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "LaborRuleSetId");
					break;
				case AuditLogTypes.LaborRuleOverridden:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "LaborRuleOverrideId");
					break;
				case AuditLogTypes.WorkingTimeOptOutRecorded:
				case AuditLogTypes.WorkingTimeOptOutWithdrawn:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "LaborRuleOptOutId");
					break;

				// Shifts SM5 (§12.3): vacancy, campaign and recall snapshots carry ids, codes and counts only (no free text is stored).
				case AuditLogTypes.VacancyCreatedManually:
				case AuditLogTypes.VacancyCancelled:
				case AuditLogTypes.VacancyFilledManually:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "StaffingVacancyId");
					break;
				case AuditLogTypes.CampaignStarted:
				case AuditLogTypes.CampaignStopped:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "VacancyCampaignId");
					break;
				case AuditLogTypes.RecallStarted:
				case AuditLogTypes.RecallClosed:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "RecallId");
					break;
				case AuditLogTypes.VacancyDeliveryPolicyChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "DepartmentId");
					break;

				// Workforce Pro SM6 (§12.3): list settings, ledger rows and forced hires carry ids, codes and hours only (no free text is stored).
				// The member a ledger row or forced hire is about becomes the row's subject.
				case AuditLogTypes.CallbackListChanged:
				case AuditLogTypes.CallbackListReset:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "CallbackListId");
					break;
				case AuditLogTypes.CallbackChargeCorrected:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "CallbackListChargeId");
					if (String.IsNullOrWhiteSpace(auditLog.ObjectId))
						auditLog.ObjectId = SnapshotValue(auditEvent, "UserId");
					break;
				case AuditLogTypes.ForcedHireAssigned:
				case AuditLogTypes.CallbackOrderOverridden:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "StaffingVacancyId");
					if (String.IsNullOrWhiteSpace(auditLog.ObjectId))
						auditLog.ObjectId = SnapshotValue(auditEvent, "UserId");
					break;

				// Department announcements (M0511): ids, times, audience and flags; the text is never in the snapshot.
				case AuditLogTypes.AnnouncementPublished:
				case AuditLogTypes.AnnouncementEdited:
				case AuditLogTypes.AnnouncementWithdrawn:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "DepartmentAnnouncementId");
					break;

				// Intake channels and private inbound dispatch numbers (M0515): settings and status; a webhook's secret and URL token are never
				// in the snapshot.
				case AuditLogTypes.IntakeChannelCreated:
				case AuditLogTypes.IntakeChannelUpdated:
				case AuditLogTypes.IntakeChannelDeleted:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "IntakeChannelId");
					break;
				case AuditLogTypes.DedicatedNumberProvisioned:
				case AuditLogTypes.DedicatedNumberUpdated:
				case AuditLogTypes.DedicatedNumberReleased:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "DepartmentPhoneNumberId");
					break;

				// Shifts SM1/SM2 (§12.3): token, template and bulk-change snapshots carry ids, kinds, scopes and counts only; a token itself is
				// never in the snapshot (only its hash is stored, and the snapshot leaves that out too).
				case AuditLogTypes.ShiftCalendarFeedTokenChanged:
				case AuditLogTypes.RosterShareLinkCreated:
				case AuditLogTypes.RosterShareLinkRevoked:
				case AuditLogTypes.StationDisplayChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "RosterShareTokenId");
					break;
				case AuditLogTypes.ShiftNotificationPolicyChanged:
				case AuditLogTypes.ShiftDispatchKillSwitchChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "DepartmentId");
					break;
				case AuditLogTypes.ShiftTemplateChanged:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "ShiftTemplateId");
					break;
				case AuditLogTypes.ShiftBulkChangeApplied:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "ShiftId");
					break;

				// Shifts SM4 (§12.4): a decision outside the approver chain. The sender's record holds ids, dates, states and the outcome, never
				// the reason or a note; the member the time off is for becomes the row's subject.
				case AuditLogTypes.TimeOffDecidedOutsideChain:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "TimeOffRequestId");
					if (String.IsNullOrWhiteSpace(auditLog.ObjectId))
						auditLog.ObjectId = SnapshotValue(auditEvent, "UserId");
					break;

				// Leave of absence (T0): the sender serializes the whole period; its free-text note is recorded only as changed or not.
				case AuditLogTypes.MemberLeavePeriodChanged:
					auditLog.Message = await GetMemberLeaveAuditMessageAsync(auditEvent, actorName, userProfileService);
					auditLog.Data = GetMemberLeaveAuditData(auditEvent);
					if (String.IsNullOrWhiteSpace(auditLog.ObjectId))
						auditLog.ObjectId = SnapshotValue(auditEvent, "UserId");
					break;

				// Deployment time reports (Phase C): the report snapshot without its entries (DeploymentService.Snapshot).
				case AuditLogTypes.TimeReportCreated:
				case AuditLogTypes.TimeReportUpdated:
				case AuditLogTypes.TimeReportSubmitted:
				case AuditLogTypes.TimeReportApproved:
				case AuditLogTypes.TimeReportVoided:
				case AuditLogTypes.TimeReportBilled:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "DeploymentTimeReportId");
					break;

				// Member wellness WL0/WL1: the senders' snapshots hold ids, categories, stages, statuses and dates, and name which protected
				// fields hold a value, never the value. The member the record is about becomes the row's subject.
				case AuditLogTypes.ResponderExposureRecorded:
				case AuditLogTypes.ResponderExposureUpdated:
				case AuditLogTypes.ResponderExposureConfirmed:
				case AuditLogTypes.ResponderExposureDismissed:
				case AuditLogTypes.ResponderExposureVoided:
				case AuditLogTypes.ResponderExposuresExported:
				case AuditLogTypes.CallExposureFlagChanged:
				case AuditLogTypes.ResponderScreeningFlagChanged:
				case AuditLogTypes.ResponderFollowUpChanged:
				case AuditLogTypes.WellnessSettingsChanged:
				case AuditLogTypes.ExposureIncidentReported:
				case AuditLogTypes.ExposureIncidentStageChanged:
				case AuditLogTypes.ExposureIncidentUpdated:
				case AuditLogTypes.ExposureIncidentFollowUpChanged:
				case AuditLogTypes.MemberInjuryReported:
				case AuditLogTypes.MemberInjuryUpdated:
				case AuditLogTypes.MemberDutyStatusChanged:
				case AuditLogTypes.MemberReturnedToDuty:
				case AuditLogTypes.MemberInjuryVoided:
				case AuditLogTypes.MedicalClearanceRecorded:
				case AuditLogTypes.MedicalClearanceVoided:
				case AuditLogTypes.OshaLogExported:
					auditLog.Data = GetSnapshotAuditData(auditEvent, "id");
					if (String.IsNullOrWhiteSpace(auditLog.ObjectId))
						auditLog.ObjectId = SnapshotValue(auditEvent, "user");
					break;

			} // end switch

			// Fallback so no audit event is ever silently dropped. Any AuditLogTypes value that
			// doesn't have an explicit case above (e.g. newly added types) would otherwise leave
			// Message empty and never be persisted. Build a generic, human-readable message
			// instead of discarding the event.
			if (String.IsNullOrWhiteSpace(auditLog.Message))
			{
				var actor = profile?.FullName?.AsFirstNameLastName;
				var action = auditService.GetAuditLogTypeString(auditEvent.Type);

				auditLog.Message = String.IsNullOrWhiteSpace(actor) ? action : $"{actor} - {action}";
			}

			if (String.IsNullOrWhiteSpace(auditLog.Data))
				auditLog.Data = "No Data";

			auditLog.LoggedOn = DateTime.UtcNow;

			return auditLog;
		}

		/// <summary>
		/// Who the message names as having acted. Service-raised events carry the "system" user id, which has no
		/// profile, and a member removed before the queue drained has none either; neither may drop the row.
		/// </summary>
		/// <summary>"Pat Lee paused recurring call Dialysis transfer" from the schedule (or occurrence / alert) snapshot the service sends.</summary>
		public static string GetRecurringCallAuditMessage(AuditEvent auditEvent, string actorName)
		{
			var snapshot = TryParseJson(auditEvent.After ?? auditEvent.Before ?? string.Empty) as JObject;
			var name = snapshot?["Name"]?.ToString();
			var schedule = String.IsNullOrWhiteSpace(name) ? "a recurring call" : $"recurring call {name}";
			var when = DateTime.TryParse(snapshot?["OccurrenceOn"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture,
				System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var occurrence)
				? $" due {occurrence:yyyy-MM-dd HH:mm} UTC"
				: string.Empty;
			var kind = snapshot?["Kind"]?.ToString();

			switch (auditEvent.Type)
			{
				case AuditLogTypes.RecurringCallCreated:
					return $"{actorName} created {schedule}";
				case AuditLogTypes.RecurringCallUpdated:
					return $"{actorName} updated {schedule}";
				case AuditLogTypes.RecurringCallPaused:
					var reason = snapshot?["PauseReason"]?.ToString();
					return String.IsNullOrWhiteSpace(reason) ? $"{actorName} paused {schedule}" : $"{actorName} paused {schedule} ({reason})";
				case AuditLogTypes.RecurringCallResumed:
					return $"{actorName} resumed {schedule}";
				case AuditLogTypes.RecurringCallDeleted:
					return $"{actorName} deleted {schedule}";
				case AuditLogTypes.RecurringCallOccurrenceSkipped:
					return $"{actorName} skipped the occurrence{when} of {schedule}";
				case AuditLogTypes.RecurringCallOccurrenceRestored:
					return $"{actorName} restored the occurrence{when} of {schedule}";
				case AuditLogTypes.RecurringCallOccurrenceCreated:
					var number = snapshot?["CallNumber"]?.ToString();
					return String.IsNullOrWhiteSpace(number)
						? $"{actorName} created the call for the occurrence{when} of {schedule}"
						: $"{actorName} created call {number} for the occurrence{when} of {schedule}";
				case AuditLogTypes.RecurringCallAlertAcknowledged:
					return $"{actorName} acknowledged a {kind ?? "recurring call"} alert{when}";
				case AuditLogTypes.RecurringCallAlertDismissed:
					return $"{actorName} dismissed a {kind ?? "recurring call"} alert{when}";
				default:
					return $"{actorName} changed {schedule}";
			}
		}

		/// <summary>
		/// The settings that changed, led by the schedule's id: the diff leaves out what did not change, and two schedules can share
		/// a name, so without it the row would not say which schedule was updated.
		/// </summary>
		public static string GetRecurringCallUpdatedAuditData(AuditEvent auditEvent)
		{
			var diff = GetSettingsChangedAuditData(auditEvent.Before, auditEvent.After);
			var snapshot = TryParseJson(auditEvent.After ?? auditEvent.Before ?? string.Empty) as JObject;
			var id = snapshot?["RecurringCallId"];

			if (id == null || id.Type == JTokenType.Null || String.IsNullOrWhiteSpace(id.ToString()))
				return diff;

			return $"RecurringCallId: {FormatJsonValue(id)}{Environment.NewLine}{diff}";
		}

		private static string GetRecurringCallAuditData(AuditEvent auditEvent)
		{
			var snapshot = TryParseJson(auditEvent.After ?? auditEvent.Before ?? string.Empty) as JObject;
			if (snapshot == null)
				return "No Data";

			var parts = new List<string>();
			foreach (var key in new[] { "RecurringCallId", "RecurringCallAlertId", "OccurrenceOn", "CallId", "CallNumber", "PauseReason", "ResumeOn" })
			{
				var value = snapshot[key];
				if (value != null && value.Type != JTokenType.Null && !String.IsNullOrWhiteSpace(value.ToString()))
					parts.Add($"{key}: {FormatJsonValue(value)}");
			}

			return parts.Any() ? String.Join(", ", parts) : "No Data";
		}

		/// <summary>
		/// A snapshot change as <see cref="GetSettingsChangedAuditData"/> lists it, led by the record's id: the diff leaves out what did
		/// not change, so without the id the row would not say which record (or whose seat) changed.
		/// </summary>
		public static string GetSnapshotAuditData(AuditEvent auditEvent, string idKey)
		{
			var diff = GetSettingsChangedAuditData(auditEvent.Before, auditEvent.After);
			var id = SnapshotValue(auditEvent, idKey);
			if (String.IsNullOrWhiteSpace(id))
				return diff;
			if (diff.Split('\n').Any(line => line.StartsWith(idKey + ":", StringComparison.OrdinalIgnoreCase)))
				return diff;

			return diff == "No Data" ? $"{idKey}: {id}" : $"{idKey}: {id}{Environment.NewLine}{diff}";
		}

		/// <summary>A top-level value of the event's After snapshot (else its Before), as text; null when neither has it.</summary>
		public static string SnapshotValue(AuditEvent auditEvent, string key)
		{
			foreach (var side in new[] { auditEvent.After, auditEvent.Before })
			{
				if (String.IsNullOrWhiteSpace(side))
					continue;
				var value = (TryParseJson(side) as JObject)?.GetValue(key, StringComparison.OrdinalIgnoreCase);
				if (value != null && value.Type != JTokenType.Null && !String.IsNullOrWhiteSpace(value.ToString()))
					return FormatJsonValue(value);
			}

			return null;
		}

		private static async Task<string> MemberNameAsync(string userId, IUserProfileService userProfileService)
		{
			if (String.IsNullOrWhiteSpace(userId))
				return "a member";
			var profile = await userProfileService.GetProfileByUserIdAsync(userId);
			var name = profile?.FullName?.AsFirstNameLastName;
			return String.IsNullOrWhiteSpace(name) ? "a member" : name;
		}

		/// <summary>"Pat Lee switched Workforce Pro on for Sam Diaz" from the seat service's { enabled, userId } snapshots.</summary>
		public static async Task<string> GetWorkforceProSeatAuditMessageAsync(AuditEvent auditEvent, string actorName, IUserProfileService userProfileService)
		{
			var member = await MemberNameAsync(String.IsNullOrWhiteSpace(auditEvent.TargetUserId) ? SnapshotValue(auditEvent, "userId") : auditEvent.TargetUserId,
				userProfileService);
			var enabled = (TryParseJson(auditEvent.After ?? string.Empty) as JObject)?.GetValue("enabled", StringComparison.OrdinalIgnoreCase);

			if (enabled != null && enabled.Type == JTokenType.Boolean)
				return enabled.Value<bool>() ? $"{actorName} switched Workforce Pro on for {member}" : $"{actorName} switched Workforce Pro off for {member}";

			return $"{actorName} changed the Workforce Pro seat of {member}";
		}

		/// <summary>"Pat Lee changed the Workforce Pro packs from 1 to 3" from the billing page's { packs, ... } snapshots.</summary>
		public static string GetWorkforceProPacksAuditMessage(AuditEvent auditEvent, string actorName)
		{
			string Packs(string side) => String.IsNullOrWhiteSpace(side) ? null
				: (TryParseJson(side) as JObject)?.GetValue("packs", StringComparison.OrdinalIgnoreCase)?.ToString();

			var before = Packs(auditEvent.Before);
			var after = Packs(auditEvent.After);
			return !String.IsNullOrWhiteSpace(before) && !String.IsNullOrWhiteSpace(after)
				? $"{actorName} changed the Workforce Pro packs from {before} to {after}"
				: $"{actorName} changed the Workforce Pro packs";
		}

		/// <summary>"Pat Lee added a leave of absence for Sam Diaz" (or changed / removed) from MemberLeaveService's period snapshots.</summary>
		public static async Task<string> GetMemberLeaveAuditMessageAsync(AuditEvent auditEvent, string actorName, IUserProfileService userProfileService)
		{
			var member = await MemberNameAsync(String.IsNullOrWhiteSpace(auditEvent.TargetUserId) ? SnapshotValue(auditEvent, "UserId") : auditEvent.TargetUserId,
				userProfileService);

			if (String.IsNullOrWhiteSpace(auditEvent.Before))
				return $"{actorName} added a leave of absence for {member}";
			if (String.IsNullOrWhiteSpace(auditEvent.After))
				return $"{actorName} removed a leave of absence for {member}";
			return $"{actorName} changed a leave of absence for {member}";
		}

		/// <summary>
		/// The leave period's changes led by its id. The kind is named; the note is free text, so it is recorded only as "(set)" or
		/// "(changed)", never its words. A side that is not a JSON object is left out rather than recorded verbatim.
		/// </summary>
		public static string GetMemberLeaveAuditData(AuditEvent auditEvent)
		{
			JObject Read(string side) => String.IsNullOrWhiteSpace(side) ? null : TryParseJson(side) as JObject;

			var before = Read(auditEvent.Before);
			var after = Read(auditEvent.After);
			string Note(JObject snapshot) => snapshot?.GetValue("Note", StringComparison.OrdinalIgnoreCase)?.Type == JTokenType.String
				? snapshot.GetValue("Note", StringComparison.OrdinalIgnoreCase).Value<string>()
				: null;

			var beforeNote = Note(before);
			var afterNote = Note(after);
			void Clean(JObject snapshot, string marker)
			{
				if (snapshot == null)
					return;
				var note = snapshot.Properties().FirstOrDefault(p => String.Equals(p.Name, "Note", StringComparison.OrdinalIgnoreCase));
				if (note != null)
					note.Value = String.IsNullOrWhiteSpace(marker) ? JValue.CreateNull() : new JValue(marker);
				var kind = snapshot.Properties().FirstOrDefault(p => String.Equals(p.Name, "Kind", StringComparison.OrdinalIgnoreCase));
				if (kind != null && kind.Value.Type == JTokenType.Integer && Enum.IsDefined(typeof(MemberLeaveKinds), kind.Value.Value<int>()))
					kind.Value = new JValue(((MemberLeaveKinds)kind.Value.Value<int>()).ToString());
			}

			Clean(before, String.IsNullOrWhiteSpace(beforeNote) ? null : "(set)");
			Clean(after, String.IsNullOrWhiteSpace(afterNote) ? null
				: !String.IsNullOrWhiteSpace(beforeNote) && !String.Equals(beforeNote, afterNote, StringComparison.Ordinal) ? "(changed)" : "(set)");

			return GetSnapshotAuditData(new AuditEvent
			{
				Before = before?.ToString(Formatting.None),
				After = after?.ToString(Formatting.None)
			}, "MemberLeavePeriodId");
		}

		private static string GetActorName(string userId, UserProfile profile)
		{
			var name = profile?.FullName?.AsFirstNameLastName;
			if (!String.IsNullOrWhiteSpace(name))
				return name;

			return String.Equals(userId, "system", StringComparison.OrdinalIgnoreCase) ? "System" : "Unknown user";
		}

		private static string GetDepartmentDeletionQueueItemAuditData(string queueItemJson, bool cancelled)
		{
			if (String.IsNullOrWhiteSpace(queueItemJson))
				return "No Data";

			try
			{
				var queueItem = JsonConvert.DeserializeObject<QueueItem>(queueItemJson);

				if (queueItem == null)
					return "No Data";

				if (cancelled)
					return $"QueueItemId: {queueItem.QueueItemId}; Scheduled deletion (UTC): {queueItem.ToBeCompletedOn:u}; OriginallyRequestedByUserId: {queueItem.QueuedByUserId}; QueuedOn (UTC): {queueItem.QueuedOn:u}";

				return $"QueueItemId: {queueItem.QueueItemId}; Scheduled deletion (UTC): {queueItem.ToBeCompletedOn:u}; RequestedByUserId: {queueItem.QueuedByUserId}";
			}
			catch (Exception ex)
			{
				// A null/malformed payload must not drop the whole audit row via the outer catch.
				Logging.LogException(ex, "AuditQueueLogic::Failed to deserialize department deletion queue item audit payload");
				return "No Data";
			}
		}

		/// <summary>
		/// Describes a settings change as one line per changed JSON value ("Path: before -> after"), whatever
		/// object the producer serialized. When there is no Before, each After value is listed as "Path: value".
		/// A side that is not JSON is recorded verbatim so the audit row is still written.
		/// </summary>
		public static string GetSettingsChangedAuditData(string before, string after)
		{
			var hasBefore = !String.IsNullOrWhiteSpace(before);
			var hasAfter = !String.IsNullOrWhiteSpace(after);

			if (!hasBefore && !hasAfter)
				return "No Data";

			var beforeToken = hasBefore ? TryParseJson(before) : null;
			var afterToken = hasAfter ? TryParseJson(after) : null;

			if ((hasBefore && beforeToken == null) || (hasAfter && afterToken == null))
				return $"Before: {(hasBefore ? before : "(none)")}; After: {(hasAfter ? after : "(none)")}";

			var beforeValues = FlattenJson(beforeToken);
			var afterValues = FlattenJson(afterToken);
			var paths = beforeValues.Keys.Concat(afterValues.Keys.Where(p => !beforeValues.ContainsKey(p)));

			var differences = new List<string>();
			foreach (var path in paths)
			{
				beforeValues.TryGetValue(path, out var beforeValue);
				afterValues.TryGetValue(path, out var afterValue);

				if (JToken.DeepEquals(beforeValue, afterValue))
					continue;

				var name = String.IsNullOrEmpty(path) ? "Value" : path;
				differences.Add(hasBefore
					? $"{name}: {FormatJsonValue(beforeValue)} -> {FormatJsonValue(afterValue)}"
					: $"{name}: {FormatJsonValue(afterValue)}");
			}

			return differences.Count == 0 ? "No Data" : String.Join(Environment.NewLine, differences);
		}

		private static JToken TryParseJson(string value)
		{
			var trimmed = value.Trim();
			if (!trimmed.StartsWith("{") && !trimmed.StartsWith("["))
				return null;

			try
			{
				// Dates stay strings so the recorded value is exactly what the producer serialized.
				using var reader = new JsonTextReader(new StringReader(trimmed)) { DateParseHandling = DateParseHandling.None };
				return JToken.ReadFrom(reader);
			}
			catch (JsonReaderException)
			{
				return null;
			}
		}

		private static Dictionary<string, JToken> FlattenJson(JToken token)
		{
			var values = new Dictionary<string, JToken>(StringComparer.Ordinal);

			if (token is JValue)
				values[token.Path] = token;
			else if (token is JContainer container)
				foreach (var value in container.Descendants().OfType<JValue>())
					values[value.Path] = value;

			return values;
		}

		private static string FormatJsonValue(JToken value)
		{
			if (value == null || value.Type == JTokenType.Null)
				return "(none)";

			return value.Type == JTokenType.String ? value.Value<string>() : value.ToString(Formatting.None);
		}
	}
}

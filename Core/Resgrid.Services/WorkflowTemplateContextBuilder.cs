using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Scriban.Runtime;

namespace Resgrid.Services
{
	/// <summary>
	/// Builds a Scriban ScriptObject context for workflow template rendering.
	/// Returns the ScriptObject as <c>object</c> to keep Scriban out of Resgrid.Model.
	/// </summary>
	public class WorkflowTemplateContextBuilder : IWorkflowTemplateContextBuilder
	{
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IUserProfileService _userProfileService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IUnitsService _unitsService;
		private readonly IDepartmentMemberSensitiveDataService _memberSensitiveDataService;
		private readonly IDepartmentProfileMediaService _departmentProfileMediaService;

		public WorkflowTemplateContextBuilder(
			IDepartmentsService departmentsService,
			IDepartmentSettingsService departmentSettingsService,
			IUserProfileService userProfileService,
			IDepartmentGroupsService departmentGroupsService,
			IPersonnelRolesService personnelRolesService,
			IUnitsService unitsService,
			IDepartmentMemberSensitiveDataService memberSensitiveDataService,
			IDepartmentProfileMediaService departmentProfileMediaService)
		{
			_departmentsService = departmentsService;
			_departmentSettingsService = departmentSettingsService;
			_userProfileService = userProfileService;
			_departmentGroupsService = departmentGroupsService;
			_personnelRolesService = personnelRolesService;
			_unitsService = unitsService;
			_memberSensitiveDataService = memberSensitiveDataService;
			_departmentProfileMediaService = departmentProfileMediaService;
		}

		public async Task<object> BuildContextAsync(
			int departmentId,
			WorkflowTriggerEventType eventType,
			string eventPayloadJson,
			CancellationToken cancellationToken)
		{
			var scriptObject = new ScriptObject();
			WorkflowTemplateFunctions.AddTo(scriptObject);

			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);
			var phoneNumber = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(departmentId);
			var branding = await _departmentProfileMediaService.GetEmailBrandingAsync(departmentId);

			AddCommonDepartmentVariables(scriptObject, department, phoneNumber, branding);
			AddCommonTimestampVariables(scriptObject, department?.TimeZone);

			string triggeringUserId = null;

			// Protocols, Training/LMS, signing and knowledge (round 7C): one table maps every payload of the content triggers.
			if (ContentWorkflowTriggers.IsContent((int)eventType))
				triggeringUserId = ContentWorkflowContext.Apply(scriptObject, eventType, eventPayloadJson);

			// Deserialize event payload and map event-specific variables
			switch (eventType)
			{
				case WorkflowTriggerEventType.CallAdded:
				case WorkflowTriggerEventType.CallUpdated:
				case WorkflowTriggerEventType.CallClosed:
				{
					var call = TryDeserialize<CallAddedEvent>(eventPayloadJson)?.Call
					           ?? TryDeserialize<CallUpdatedEvent>(eventPayloadJson)?.Call
					           ?? TryDeserialize<CallClosedEvent>(eventPayloadJson)?.Call;
					if (call != null)
					{
						await MapCallVariablesAsync(scriptObject, call, departmentId, cancellationToken);
						triggeringUserId = call.ReportingUserId;
					}
					break;
				}
				case WorkflowTriggerEventType.UnitStatusChanged:
				{
					var evt = TryDeserialize<UnitStatusEvent>(eventPayloadJson);
					if (evt != null) MapUnitStatusVariables(scriptObject, evt.Status, evt.PreviousStatus);
					break;
				}
				case WorkflowTriggerEventType.PersonnelStaffingChanged:
				{
					var evt = TryDeserialize<UserStaffingEvent>(eventPayloadJson);
					if (evt != null)
					{
						MapStaffingVariables(scriptObject, evt.Staffing, evt.PreviousStaffing);
						triggeringUserId = evt.Staffing?.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.PersonnelStatusChanged:
				{
					var evt = TryDeserialize<UserStatusEvent>(eventPayloadJson);
					if (evt != null)
					{
						MapPersonnelStatusVariables(scriptObject, evt.Status, evt.PreviousStatus);
						triggeringUserId = evt.Status?.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.UserCreated:
				{
					var evt = TryDeserialize<UserCreatedEvent>(eventPayloadJson);
					if (evt != null)
					{
						var newUser = new ScriptObject();
						newUser["id"] = evt.User?.Id;
						newUser["username"] = evt.User?.UserName;
						newUser["email"] = evt.User?.Email;
						newUser["name"] = evt.Name;
						scriptObject["new_user"] = newUser;
						triggeringUserId = evt.User?.Id;
					}
					break;
				}
				case WorkflowTriggerEventType.UserAssignedToGroup:
				{
					var evt = TryDeserialize<UserAssignedToGroupEvent>(eventPayloadJson);
					if (evt != null)
					{
						MapGroupVariables(scriptObject, evt.Group, "group");
						MapGroupVariables(scriptObject, evt.PreviousGroup, "previous_group");
						var assignedUser = new ScriptObject();
						assignedUser["id"] = evt.UserId;
						assignedUser["name"] = evt.Name;
						scriptObject["assigned_user"] = assignedUser;
						triggeringUserId = evt.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.DocumentAdded:
				{
					var evt = TryDeserialize<DocumentAddedEvent>(eventPayloadJson);
					if (evt?.Document != null)
					{
						MapDocumentVariables(scriptObject, evt.Document);
						triggeringUserId = evt.Document.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.NoteAdded:
				{
					var evt = TryDeserialize<NoteAddedEvent>(eventPayloadJson);
					if (evt?.Note != null)
					{
						MapNoteVariables(scriptObject, evt.Note);
						triggeringUserId = evt.Note.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.UnitAdded:
				{
					var evt = TryDeserialize<UnitAddedEvent>(eventPayloadJson);
					if (evt?.Unit != null) MapUnitVariables(scriptObject, evt.Unit);
					break;
				}
				case WorkflowTriggerEventType.LogAdded:
				{
					var evt = TryDeserialize<LogAddedEvent>(eventPayloadJson);
					if (evt?.Log != null)
					{
						MapLogVariables(scriptObject, evt.Log);
						triggeringUserId = evt.Log.LoggedByUserId;
					}
					break;
				}
				case WorkflowTriggerEventType.CalendarEventAdded:
				case WorkflowTriggerEventType.CalendarEventUpdated:
				{
					var item = TryDeserialize<CalendarEventAddedEvent>(eventPayloadJson)?.Item
					           ?? TryDeserialize<CalendarEventUpdatedEvent>(eventPayloadJson)?.Item;
					if (item != null)
					{
						MapCalendarVariables(scriptObject, item);
						triggeringUserId = item.CreatorUserId;
					}
					break;
				}
				case WorkflowTriggerEventType.ShiftCreated:
				case WorkflowTriggerEventType.ShiftUpdated:
				{
					var shiftEvt = TryDeserialize<ShiftCreatedEvent>(eventPayloadJson);
					var shiftUpdEvt = TryDeserialize<ShiftUpdatedEvent>(eventPayloadJson);
					var shiftItem = shiftEvt?.Item ?? shiftUpdEvt?.Item;
					if (shiftItem != null) MapShiftVariables(scriptObject, shiftItem, shiftEvt?.DepartmentNumber ?? shiftUpdEvt?.DepartmentNumber);
					break;
				}
				case WorkflowTriggerEventType.ResourceOrderAdded:
				{
					var evt = TryDeserialize<ResourceOrderAddedEvent>(eventPayloadJson);
					if (evt?.Order != null) MapResourceOrderVariables(scriptObject, evt.Order);
					break;
				}
				case WorkflowTriggerEventType.ShiftTradeRequested:
				{
					var evt = TryDeserialize<ShiftTradeRequestedEvent>(eventPayloadJson);
					if (evt != null)
					{
						var st = new ScriptObject();
						st["id"] = evt.ShiftSignupTradeId;
						st["department_number"] = evt.DepartmentNumber;
						scriptObject["shift_trade"] = st;
					}
					break;
				}
				case WorkflowTriggerEventType.ShiftTradeFilled:
				{
					var evt = TryDeserialize<ShiftTradeFilledEvent>(eventPayloadJson);
					if (evt != null)
					{
						var st = new ScriptObject();
						st["id"] = evt.ShiftSignupTradeId;
						st["filled_by_user_id"] = evt.UserId;
						st["department_number"] = evt.DepartmentNumber;
						scriptObject["shift_trade"] = st;
						triggeringUserId = evt.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.MessageSent:
				{
					var evt = TryDeserialize<MessageSentEvent>(eventPayloadJson);
					if (evt?.Message != null)
					{
						MapMessageVariables(scriptObject, evt.Message);
						triggeringUserId = evt.Message.SendingUserId;
					}
					break;
				}
				case WorkflowTriggerEventType.TrainingAdded:
				case WorkflowTriggerEventType.TrainingUpdated:
				{
					var trainingItem = TryDeserialize<TrainingAddedEvent>(eventPayloadJson)?.Training
					                   ?? TryDeserialize<TrainingUpdatedEvent>(eventPayloadJson)?.Training;
					if (trainingItem != null)
					{
						MapTrainingVariables(scriptObject, trainingItem);
						triggeringUserId = trainingItem.CreatedByUserId;
					}
					break;
				}
				case WorkflowTriggerEventType.InventoryAdjusted:
				case WorkflowTriggerEventType.InventoryTransferCompleted:
				case WorkflowTriggerEventType.InventoryIssued:
				case WorkflowTriggerEventType.InventoryReturned:
				case WorkflowTriggerEventType.InventoryAssetStatusChanged:
				case WorkflowTriggerEventType.InventoryPurchaseOrderReceived:
				case WorkflowTriggerEventType.InventoryLowStock:
				case WorkflowTriggerEventType.InventoryExpiring:
				case WorkflowTriggerEventType.InventoryCountCompleted:
				case WorkflowTriggerEventType.InventoryReturnOverdue:
				case WorkflowTriggerEventType.InventoryDepartedHolder:
				case WorkflowTriggerEventType.ControlledSubstanceRecorded:
				{
					var modern = string.IsNullOrWhiteSpace(eventPayloadJson) ? null : JsonConvert.DeserializeObject<RecordsWorkflowEvent>(eventPayloadJson, new JsonSerializerSettings { FloatParseHandling = FloatParseHandling.Decimal });
					if (Resgrid.Model.Inventories.InventoryWorkflowPayload.IsInventory(modern?.Payload) || eventType != WorkflowTriggerEventType.InventoryAdjusted)
					{
						MapModernInventoryVariables(scriptObject, modern, eventType == WorkflowTriggerEventType.InventoryAdjusted);
						break;
					}
					// Existing InventoryAdjusted templates can still render historical top-level legacy events.
					var evt = TryDeserialize<InventoryAdjustedEvent>(eventPayloadJson);
					if (evt?.Inventory != null)
					{
						MapInventoryVariables(scriptObject, evt.Inventory, evt.PreviousAmount);
						triggeringUserId = evt.Inventory.AddedByUserId;
					}
					break;
				}
				case WorkflowTriggerEventType.CertificationExpiring:
				{
					var evt = TryDeserialize<CertificationExpiringEvent>(eventPayloadJson);
					if (evt?.Certification != null)
					{
						MapCertificationVariables(scriptObject, evt.Certification, evt.DaysUntilExpiry, evt.TypeCode, evt.TypeName);
						triggeringUserId = evt.Certification.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.CertificationAdded:
				{
					var evt = TryDeserialize<CertificationAddedEvent>(eventPayloadJson);
					if (evt?.Certification != null)
					{
						MapCertificationVariables(scriptObject, evt.Certification, DaysUntil(evt.Certification.ExpiresOn), evt.TypeCode, evt.TypeName);
						triggeringUserId = evt.Certification.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.CertificationRenewed:
				{
					var evt = TryDeserialize<CertificationRenewedEvent>(eventPayloadJson);
					if (evt?.Certification != null)
					{
						MapCertificationVariables(scriptObject, evt.Certification, DaysUntil(evt.Certification.ExpiresOn), evt.TypeCode, evt.TypeName);
						((ScriptObject)scriptObject["certification"])["previous_expires_on"] = evt.PreviousExpiresOn;
						triggeringUserId = evt.Certification.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.CertificationExpired:
				{
					var evt = TryDeserialize<CertificationExpiredEvent>(eventPayloadJson);
					if (evt?.Certification != null)
					{
						MapCertificationVariables(scriptObject, evt.Certification, DaysUntil(evt.Certification.ExpiresOn), evt.TypeCode, evt.TypeName);
						triggeringUserId = evt.Certification.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.CertificationStatusChanged:
				{
					var evt = TryDeserialize<CertificationStatusChangedEvent>(eventPayloadJson);
					if (evt?.Certification != null)
					{
						MapCertificationVariables(scriptObject, evt.Certification, DaysUntil(evt.Certification.ExpiresOn), evt.TypeCode, evt.TypeName);
						var c = (ScriptObject)scriptObject["certification"];
						c["old_status"] = evt.OldStatus;
						c["new_status"] = evt.NewStatus;
						c["reason"] = ProtectedDataEnvelope.SafeDisplay(evt.Reason) ?? string.Empty;
						triggeringUserId = evt.Certification.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.CertificationRemoved:
				{
					var evt = TryDeserialize<CertificationRemovedEvent>(eventPayloadJson);
					if (evt?.Certification != null)
					{
						MapCertificationVariables(scriptObject, evt.Certification, DaysUntil(evt.Certification.ExpiresOn), evt.TypeCode, evt.TypeName);
						((ScriptObject)scriptObject["certification"])["removed_by_user_id"] = evt.RemovedByUserId ?? string.Empty;
						triggeringUserId = evt.Certification.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.CertificationCreditAdded:
				{
					var evt = TryDeserialize<CertificationCreditAddedEvent>(eventPayloadJson);
					if (evt?.Certification != null)
					{
						MapCertificationVariables(scriptObject, evt.Certification, DaysUntil(evt.Certification.ExpiresOn), evt.TypeCode, evt.TypeName);
						var credit = new ScriptObject();
						credit["id"] = evt.PersonnelCertificationCreditId;
						credit["date"] = evt.CreditDate;
						credit["hours"] = evt.Hours;
						credit["category"] = evt.Category;
						credit["added_by_user_id"] = evt.AddedByUserId ?? string.Empty;
						scriptObject["credit"] = credit;
						triggeringUserId = evt.Certification.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.UnitCertificationAdded:
				{
					var evt = TryDeserialize<UnitCertificationAddedEvent>(eventPayloadJson);
					if (evt?.Certification != null)
						MapUnitCertificationVariables(scriptObject, evt.Certification, evt.UnitName, evt.TypeCode, evt.TypeName, DaysUntil(evt.Certification.ExpiresOn));
					break;
				}
				case WorkflowTriggerEventType.UnitCertificationStatusChanged:
				{
					var evt = TryDeserialize<UnitCertificationStatusChangedEvent>(eventPayloadJson);
					if (evt?.Certification != null)
					{
						MapUnitCertificationVariables(scriptObject, evt.Certification, evt.UnitName, evt.TypeCode, evt.TypeName, DaysUntil(evt.Certification.ExpiresOn));
						var u = (ScriptObject)scriptObject["unit_certification"];
						u["old_status"] = evt.OldStatus;
						u["new_status"] = evt.NewStatus;
						u["reason"] = ProtectedDataEnvelope.SafeDisplay(evt.Reason) ?? string.Empty;
					}
					break;
				}
				case WorkflowTriggerEventType.UnitCertificationRemoved:
				{
					var evt = TryDeserialize<UnitCertificationRemovedEvent>(eventPayloadJson);
					if (evt?.Certification != null)
					{
						MapUnitCertificationVariables(scriptObject, evt.Certification, evt.UnitName, evt.TypeCode, evt.TypeName, DaysUntil(evt.Certification.ExpiresOn));
						((ScriptObject)scriptObject["unit_certification"])["removed_by_user_id"] = evt.RemovedByUserId ?? string.Empty;
					}
					break;
				}
				case WorkflowTriggerEventType.CertificationRoleRemoved:
				{
					var evt = TryDeserialize<CertificationRoleRemovedEvent>(eventPayloadJson);
					if (evt != null)
					{
						var r = new ScriptObject();
						r["user_id"] = evt.UserId ?? string.Empty;
						r["role_id"] = evt.PersonnelRoleId;
						r["role_name"] = evt.RoleName ?? string.Empty;
						r["type_code"] = evt.TypeCode ?? string.Empty;
						r["type_name"] = evt.TypeName ?? string.Empty;
						r["expires_on"] = evt.ExpiresOn;
						r["grace_deadline"] = evt.GraceDeadline;
						scriptObject["removal"] = r;
						triggeringUserId = evt.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.UnitCertificationExpiring:
				{
					var evt = TryDeserialize<UnitCertificationExpiringEvent>(eventPayloadJson);
					if (evt?.Certification != null)
						MapUnitCertificationVariables(scriptObject, evt.Certification, evt.UnitName, evt.TypeCode, evt.TypeName, evt.DaysUntilExpiry);
					break;
				}
				case WorkflowTriggerEventType.UnitCertificationExpired:
				{
					var evt = TryDeserialize<UnitCertificationExpiredEvent>(eventPayloadJson);
					if (evt?.Certification != null)
						MapUnitCertificationVariables(scriptObject, evt.Certification, evt.UnitName, evt.TypeCode, evt.TypeName, DaysUntil(evt.Certification.ExpiresOn));
					break;
				}
				case WorkflowTriggerEventType.FormSubmitted:
				{
					var evt = TryDeserialize<FormSubmittedEvent>(eventPayloadJson);
					if (evt?.Form != null)
					{
						var form = new ScriptObject();
						form["id"] = evt.Form.FormId;
						form["name"] = evt.Form.Name;
						form["type"] = evt.Form.Type;
						form["submitted_data"] = evt.SubmittedData;
						form["submitted_by_user_id"] = evt.SubmittedByUserId;
						form["submitted_on"] = evt.SubmittedOn;
						scriptObject["form"] = form;
						triggeringUserId = evt.SubmittedByUserId;
					}
					break;
				}
				case WorkflowTriggerEventType.PersonnelRoleChanged:
				{
					var evt = TryDeserialize<PersonnelRoleChangedEvent>(eventPayloadJson);
					if (evt != null)
					{
						var roleChange = new ScriptObject();
						roleChange["user_id"] = evt.UserId;
						roleChange["role_id"] = evt.PersonnelRoleId;
						roleChange["role_name"] = evt.RoleName;
						roleChange["role_description"] = evt.RoleDescription;
						roleChange["action"] = evt.Action;
						scriptObject["role_change"] = roleChange;
						triggeringUserId = evt.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.GroupAdded:
				case WorkflowTriggerEventType.GroupUpdated:
				{
					var grp = TryDeserialize<GroupAddedEvent>(eventPayloadJson)?.Group
					          ?? TryDeserialize<GroupUpdatedEvent>(eventPayloadJson)?.Group;
					if (grp != null) MapGroupVariables(scriptObject, grp, "group");
					break;
				}
				case WorkflowTriggerEventType.CommandEstablished:
				case WorkflowTriggerEventType.CommandTransferred:
				case WorkflowTriggerEventType.IncidentClosed:
				case WorkflowTriggerEventType.ResourceAssigned:
				case WorkflowTriggerEventType.ResourceReleased:
				case WorkflowTriggerEventType.ObjectiveCompleted:
				case WorkflowTriggerEventType.CriticalParDetected:
				case WorkflowTriggerEventType.IncidentRoleAssigned:
				case WorkflowTriggerEventType.AdHocResourceCreated:
				case WorkflowTriggerEventType.IncidentChannelOpened:
				case WorkflowTriggerEventType.PublicIncidentNoteAdded:
				case WorkflowTriggerEventType.InternalIncidentNoteAdded:
				case WorkflowTriggerEventType.PublicIncidentDocumentAdded:
				case WorkflowTriggerEventType.InternalIncidentDocumentAdded:
				case WorkflowTriggerEventType.IncidentNoteRemoved:
				case WorkflowTriggerEventType.IncidentDocumentRemoved:
				case WorkflowTriggerEventType.IncidentActionPlanUpdated:
				case WorkflowTriggerEventType.IncidentCommandPostUpdated:
				case WorkflowTriggerEventType.IncidentPublicSharingEnabled:
				case WorkflowTriggerEventType.IncidentPublicSharingDisabled:
				{
					triggeringUserId = MapIncidentVariables(scriptObject, eventPayloadJson);
					break;
				}
				case WorkflowTriggerEventType.RunCardActivated:
				{
					var evt = TryDeserialize<RunCardActivatedEvent>(eventPayloadJson);
					if (evt != null)
					{
						var rc = new ScriptObject();
						rc["call_id"] = evt.CallId;
						rc["run_card_id"] = evt.RunCardId;
						rc["run_card_name"] = evt.RunCardName ?? string.Empty;
						rc["alarm_level"] = evt.AlarmLevel;
						rc["mode"] = evt.ModeUsed;
						rc["was_auto_dispatched"] = evt.WasAutoDispatched;
						rc["unit_count"] = evt.UnitIds?.Count ?? 0;
						rc["personnel_count"] = evt.UserIds?.Count ?? 0;
						scriptObject["run_card"] = rc;
					}
					break;
				}
				case WorkflowTriggerEventType.CallAlarmEscalated:
				{
					var evt = TryDeserialize<CallAlarmEscalatedEvent>(eventPayloadJson);
					if (evt != null)
					{
						var esc = new ScriptObject();
						esc["call_id"] = evt.CallId;
						esc["previous_alarm_level"] = evt.PreviousAlarmLevel;
						esc["new_alarm_level"] = evt.NewAlarmLevel;
						esc["added_unit_count"] = evt.AddedUnitIds?.Count ?? 0;
						esc["added_personnel_count"] = evt.AddedUserIds?.Count ?? 0;
						scriptObject["escalation"] = esc;
					}
					break;
				}
				case WorkflowTriggerEventType.DispatchShortfallDetected:
				{
					var evt = TryDeserialize<DispatchShortfallEvent>(eventPayloadJson);
					if (evt != null)
					{
						var sf = new ScriptObject();
						sf["call_id"] = evt.CallId;
						sf["run_card_id"] = evt.RunCardId;
						sf["alarm_level"] = evt.AlarmLevel;
						sf["shortfall_count"] = evt.Shortfalls?.Count ?? 0;
						sf["summary"] = evt.Shortfalls != null
							? string.Join("; ", evt.Shortfalls.Select(s => $"{(s.IsUnitRequirement ? "Unit type" : "Role")} {s.TypeOrRoleName ?? s.TypeOrRoleId.ToString()}: {s.FilledCount}/{s.RequiredCount}"))
							: string.Empty;
						scriptObject["shortfall"] = sf;
					}
					break;
				}
				case WorkflowTriggerEventType.RecurringCallScheduleCreated:
				case WorkflowTriggerEventType.RecurringCallScheduleUpdated:
				case WorkflowTriggerEventType.RecurringCallSchedulePaused:
				case WorkflowTriggerEventType.RecurringCallScheduleResumed:
				case WorkflowTriggerEventType.RecurringCallScheduleDeleted:
				{
					var evt = TryDeserialize<RecurringCallScheduleEvent>(eventPayloadJson);
					if (evt != null)
					{
						var rc = new ScriptObject();
						rc["id"] = evt.RecurringCallId;
						rc["name"] = evt.Name;
						rc["change"] = evt.Change.ToString();
						rc["nature"] = evt.NatureOfCall;
						rc["address"] = evt.Address;
						rc["facility_name"] = evt.FacilityName;
						rc["destination_name"] = evt.DestinationName;
						rc["contact_name"] = evt.ScheduleContactName;
						rc["contact_number"] = evt.ScheduleContactNumber;
						// Gregorian whatever the worker's culture, as the preview shows them.
						rc["starts_on"] = evt.StartsOn.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
						rc["ends_on"] = evt.EndsOn?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
						rc["times"] = evt.Times;
						rc["mode"] = evt.CreationMode == (int)RecurringCallCreationModes.Dispatcher ? "Dispatcher" : "Automatic";
						rc["use_run_card"] = evt.UseRunCard;
						rc["is_active"] = evt.IsActive;
						rc["pause_reason"] = evt.PauseReason;
						rc["resume_on"] = evt.ResumeOn?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
						rc["next_occurrence_on"] = evt.NextOccurrenceOn;
						scriptObject["recurring_call"] = rc;
						// Who changed it (none for the worker's automatic resume): the common user.* block.
						triggeringUserId = evt.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.RecurringCallOccurrenceCreated:
				case WorkflowTriggerEventType.RecurringCallOccurrenceSkipped:
				case WorkflowTriggerEventType.RecurringCallOccurrenceDispatched:
				{
					var evt = TryDeserialize<RecurringCallOccurrenceEvent>(eventPayloadJson);
					if (evt != null)
					{
						var oc = new ScriptObject();
						oc["recurring_call_id"] = evt.RecurringCallId;
						oc["name"] = evt.Name;
						oc["change"] = evt.Change.ToString();
						oc["occurrence_on"] = evt.OccurrenceOn;
						oc["call_id"] = evt.CallId ?? 0;
						oc["call_number"] = evt.CallNumber;
						oc["by_dispatcher"] = evt.ByDispatcher;
						oc["unit_count"] = evt.UnitCount;
						oc["personnel_count"] = evt.PersonnelCount;
						oc["group_count"] = evt.GroupCount;
						oc["role_count"] = evt.RoleCount;
						oc["unavailable_count"] = evt.UnavailableCount;
						oc["run_card_applied"] = evt.RunCardApplied;
						scriptObject["occurrence"] = oc;
						// The dispatcher who created, skipped or sent it (none for the worker): the common user.* block.
						triggeringUserId = evt.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.RecurringCallAlertRaised:
				case WorkflowTriggerEventType.RecurringCallAlertResolved:
				{
					var evt = TryDeserialize<RecurringCallAlertEvent>(eventPayloadJson);
					if (evt != null)
					{
						var al = new ScriptObject();
						al["id"] = evt.AlertId;
						al["recurring_call_id"] = evt.RecurringCallId;
						al["name"] = evt.Name;
						al["kind"] = evt.KindName;
						al["occurrence_on"] = evt.OccurrenceOn;
						al["call_id"] = evt.CallId ?? 0;
						al["reason"] = evt.Reason;
						al["unavailable_unit_count"] = evt.UnavailableUnitCount;
						al["unavailable_personnel_count"] = evt.UnavailablePersonnelCount;
						al["resolution"] = evt.Resolution;
						al["raised"] = evt.Raised;
						scriptObject["alert"] = al;
					}
					break;
				}
				case WorkflowTriggerEventType.SignatureRequested:
				case WorkflowTriggerEventType.SignatureCompleted:
				case WorkflowTriggerEventType.SignatureDeclined:
				case WorkflowTriggerEventType.SignatureExpired:
				{
					var evt = TryDeserialize<SignatureRequestEvent>(eventPayloadJson);
					if (evt != null)
					{
						var sg = new ScriptObject();
						sg["request_id"] = evt.SignatureRequestId;
						sg["subject_kind"] = evt.SubjectKind;
						sg["subject_id"] = evt.SubjectId;
						sg["title"] = evt.Title;
						sg["channel"] = evt.Channel;
						sg["status"] = evt.Status;
						sg["signer_count"] = evt.SignerCount;
						sg["signed_count"] = evt.SignedCount;
						sg["content_code"] = evt.ContentCode;
						sg["expires_on"] = evt.ExpiresOn;
						sg["sealed_document_id"] = evt.SealedDocumentId ?? 0;
						scriptObject["signature"] = sg;
						triggeringUserId = evt.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.TrainingAssigned:
				case WorkflowTriggerEventType.TrainingCompleted:
				case WorkflowTriggerEventType.TrainingFailed:
				case WorkflowTriggerEventType.TrainingOverdue:
				case WorkflowTriggerEventType.RequirementAtRisk:
				case WorkflowTriggerEventType.RequirementEnforced:
				{
					var evt = TryDeserialize<TrainingWorkflowEvent>(eventPayloadJson);
					if (evt != null)
					{
						var te = new ScriptObject();
						te["change"] = evt.Change.ToString();
						te["user_id"] = evt.UserId;
						te["subject"] = evt.Subject;
						te["requirement_id"] = evt.RequirementId ?? 0;
						te["requirement_name"] = evt.RequirementName;
						te["requirement_kind"] = evt.RequirementKind;
						te["course_id"] = evt.CourseId ?? 0;
						te["path_id"] = evt.PathId ?? 0;
						te["training_name"] = evt.TrainingName;
						te["state"] = evt.State;
						te["due_on"] = evt.DueOn;
						te["completed_on"] = evt.CompletedOn;
						te["days"] = evt.Days ?? 0;
						te["certification_type_id"] = evt.CertificationTypeId ?? 0;
						te["certification_type_name"] = evt.CertificationTypeName;
						te["score"] = evt.Score ?? 0m;
						scriptObject["training_event"] = te;
						triggeringUserId = evt.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.ApprovalRequested:
				case WorkflowTriggerEventType.ApprovalGranted:
				case WorkflowTriggerEventType.ApprovalRejected:
				case WorkflowTriggerEventType.ApprovalEscalated:
				{
					var evt = TryDeserialize<ApprovalWorkflowEvent>(eventPayloadJson);
					if (evt != null)
					{
						var ap = new ScriptObject();
						ap["change"] = evt.Change.ToString();
						ap["id"] = evt.ApprovalRequestId;
						ap["subject_kind"] = evt.SubjectKind;
						ap["subject_id"] = evt.SubjectId;
						ap["title"] = evt.Title;
						ap["amount"] = evt.Amount ?? 0m;
						ap["currency"] = evt.Currency;
						ap["submitted_by_user_id"] = evt.SubmittedByUserId;
						ap["user_id"] = evt.UserId;
						ap["step_label"] = evt.StepLabel;
						ap["reason"] = evt.Reason;
						ap["content_code"] = evt.ContentCode;
						scriptObject["approval"] = ap;
						triggeringUserId = evt.UserId ?? evt.SubmittedByUserId;
					}
					break;
				}
				case WorkflowTriggerEventType.ClassSessionScheduled:
				case WorkflowTriggerEventType.ClassSessionCancelled:
				case WorkflowTriggerEventType.ClassSessionSignedOff:
				case WorkflowTriggerEventType.ClassWaitlistPromoted:
				{
					var evt = TryDeserialize<TrainingClassWorkflowEvent>(eventPayloadJson);
					if (evt != null)
					{
						var tc = new ScriptObject();
						tc["change"] = evt.Change.ToString();
						tc["session_id"] = evt.SessionId;
						tc["title"] = evt.Title;
						tc["course_kind"] = evt.CourseKind;
						tc["course_id"] = evt.CourseId ?? 0;
						tc["training_id"] = evt.TrainingId ?? 0;
						tc["starts_on"] = evt.StartsOn;
						tc["ends_on"] = evt.EndsOn;
						tc["capacity"] = evt.Capacity;
						tc["enrolled"] = evt.Enrolled;
						tc["waitlisted"] = evt.Waitlisted;
						tc["attended"] = evt.Attended;
						tc["absent"] = evt.Absent;
						tc["series_key"] = evt.SeriesKey;
						tc["user_id"] = evt.UserId;
						tc["is_external_learner"] = evt.IsExternalLearner;
						tc["acting_user_id"] = evt.ActingUserId;
						scriptObject["training_class"] = tc;
						// An external learner is never a member: the user.* block only follows a member.
						triggeringUserId = evt.IsExternalLearner ? evt.ActingUserId : evt.UserId ?? evt.ActingUserId;
					}
					break;
				}
				case WorkflowTriggerEventType.TrainingCompletionRecorded:
				{
					var evt = TryDeserialize<TrainingCompletionRecordedEvent>(eventPayloadJson);
					if (evt != null)
					{
						var rc = new ScriptObject();
						rc["id"] = evt.RecordingId;
						rc["user_id"] = evt.UserId;
						rc["is_external_learner"] = evt.IsExternalLearner;
						rc["recorded_by_user_id"] = evt.RecordedByUserId;
						rc["target_kind"] = evt.TargetKind;
						rc["target_id"] = evt.TargetId;
						rc["target_name"] = evt.TargetName;
						rc["source"] = evt.Source;
						rc["session_id"] = evt.SessionId ?? 0;
						rc["learning_record_id"] = evt.LearningRecordId ?? 0;
						rc["certification_id"] = evt.CertificationId ?? 0;
						rc["quiz_waived"] = evt.QuizWaived;
						rc["attestation_version"] = evt.AttestationVersion;
						rc["completed_on"] = evt.CompletedOn;
						scriptObject["recorded_completion"] = rc;
						triggeringUserId = evt.IsExternalLearner ? evt.RecordedByUserId : evt.UserId;
					}
					break;
				}
				case WorkflowTriggerEventType.ExternalLearnerRegistered:
				case WorkflowTriggerEventType.ExternalLearnerEnrolled:
				case WorkflowTriggerEventType.ExternalLearnerCompletedCourse:
				{
					var evt = TryDeserialize<ExternalLearnerWorkflowEvent>(eventPayloadJson);
					if (evt != null)
					{
						var xl = new ScriptObject();
						xl["change"] = evt.Change.ToString();
						xl["id"] = evt.LearnerId;
						xl["user_id"] = evt.LearnerUserId;
						xl["source"] = evt.Source;
						xl["subject"] = evt.Subject;
						xl["session_id"] = evt.SessionId ?? 0;
						xl["course_id"] = evt.CourseId ?? 0;
						xl["title"] = evt.Title;
						xl["status"] = evt.Status;
						xl["fee"] = evt.Fee ?? 0m;
						xl["currency"] = evt.Currency;
						xl["starts_on"] = evt.StartsOn;
						xl["completed_on"] = evt.CompletedOn;
						xl["learning_record_id"] = evt.LearningRecordId ?? 0;
						scriptObject["external_learner"] = xl;
					}
					break;
				}
				case WorkflowTriggerEventType.StationCoverageGapDetected:
				{
					var evt = TryDeserialize<StationCoverageGapEvent>(eventPayloadJson);
					if (evt != null)
					{
						var gap = new ScriptObject();
						gap["call_id"] = evt.CallId ?? 0;
						gap["gap_count"] = evt.MoveUps?.Count ?? 0;
						gap["summary"] = evt.MoveUps != null
							? string.Join("; ", evt.MoveUps.Select(m => $"{m.StationGroupName}: {m.AvailableAfterDispatch}/{m.MinimumRequired} {(m.UnitTypeName ?? m.PersonnelRoleName ?? string.Empty)}"))
							: string.Empty;
						scriptObject["coverage_gap"] = gap;
					}
					break;
				}
				case WorkflowTriggerEventType.InvoiceCreated:
				case WorkflowTriggerEventType.InvoiceSent:
				case WorkflowTriggerEventType.InvoicePaymentRecorded:
				case WorkflowTriggerEventType.InvoicePaid:
				case WorkflowTriggerEventType.InvoiceOverdue:
				case WorkflowTriggerEventType.InvoiceVoided:
				case WorkflowTriggerEventType.InvoicePaymentRefunded:
				case WorkflowTriggerEventType.InvoicePaymentDisputed:
				{
					var invoiceEvent = TryDeserialize<RecordsWorkflowEvent>(eventPayloadJson);
					var invoicePayload = invoiceEvent?.Payload ?? new JObject(); var invoice = new ScriptObject();
					foreach (var pair in Resgrid.Model.Invoicing.InvoiceWorkflowPayload.Variables) invoice[pair.Variable] = ToScriptValue(invoicePayload[pair.Property]);
					var invoiceId = invoicePayload["InvoiceId"]?.Type == JTokenType.String ? invoicePayload["InvoiceId"].Value<string>() : null;
					invoice["url"] = string.IsNullOrWhiteSpace(invoiceId)
						? string.Empty
						: $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/Invoicing/View/{invoiceId}";
					scriptObject["invoice"] = invoice;
					break;
				}
				case WorkflowTriggerEventType.DeploymentCreated:
				case WorkflowTriggerEventType.DeploymentStatusChanged:
				case WorkflowTriggerEventType.DeploymentRosterChanged:
				case WorkflowTriggerEventType.DeploymentExpenseAdded:
				case WorkflowTriggerEventType.TimeReportSubmitted:
				case WorkflowTriggerEventType.TimeReportApproved:
				case WorkflowTriggerEventType.TimeReportCreated:
				case WorkflowTriggerEventType.TimeReportVoided:
				case WorkflowTriggerEventType.DeploymentAttachmentAdded:
				{
					var deploymentEvent = TryDeserialize<RecordsWorkflowEvent>(eventPayloadJson);
					var deploymentPayload = deploymentEvent?.Payload ?? new JObject(); var deployment = new ScriptObject();
					foreach (var pair in Resgrid.Model.Invoicing.DeploymentWorkflowPayload.Variables) deployment[pair.Variable] = ToScriptValue(deploymentPayload[pair.Property]);
					var deploymentId = deploymentPayload["DeploymentId"]?.Type == JTokenType.String ? deploymentPayload["DeploymentId"].Value<string>() : null;
					deployment["url"] = string.IsNullOrWhiteSpace(deploymentId)
						? string.Empty
						: $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/Deployments/View/{deploymentId}";
					scriptObject["deployment"] = deployment;
					break;
				}
				case WorkflowTriggerEventType.BidCreated:
				case WorkflowTriggerEventType.BidSent:
				case WorkflowTriggerEventType.BidAccepted:
				case WorkflowTriggerEventType.BidDeclined:
				case WorkflowTriggerEventType.BidExpired:
				{
					var bidEvent = TryDeserialize<RecordsWorkflowEvent>(eventPayloadJson);
					var bidPayload = bidEvent?.Payload ?? new JObject(); var bid = new ScriptObject();
					foreach (var pair in Resgrid.Model.Invoicing.ContractorWorkflowPayload.BidVariables) bid[pair.Variable] = ToScriptValue(bidPayload[pair.Property]);
					var bidId = bidPayload["BidId"]?.Type == JTokenType.String ? bidPayload["BidId"].Value<string>() : null;
					bid["url"] = string.IsNullOrWhiteSpace(bidId) ? string.Empty : $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/Bids/View/{bidId}";
					scriptObject["bid"] = bid;
					break;
				}
				case WorkflowTriggerEventType.ContractStatusChanged:
				case WorkflowTriggerEventType.ContractExpiring:
				{
					var contractEvent = TryDeserialize<RecordsWorkflowEvent>(eventPayloadJson);
					var contractPayload = contractEvent?.Payload ?? new JObject(); var contract = new ScriptObject();
					foreach (var pair in Resgrid.Model.Invoicing.ContractorWorkflowPayload.ContractVariables) contract[pair.Variable] = ToScriptValue(contractPayload[pair.Property]);
					var contractId = contractPayload["ServiceContractId"]?.Type == JTokenType.String ? contractPayload["ServiceContractId"].Value<string>() : null;
					contract["url"] = string.IsNullOrWhiteSpace(contractId) ? string.Empty : $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/Contracts/View/{contractId}";
					scriptObject["contract"] = contract;
					break;
				}
				case WorkflowTriggerEventType.AssetServiceDue:
				case WorkflowTriggerEventType.AssetServiceFailed:
				{
					var assetEvent = TryDeserialize<RecordsWorkflowEvent>(eventPayloadJson);
					var assetPayload = JObject.Parse(Resgrid.Model.Readiness.AssetLifecycleWorkflowPayload.Routing(assetEvent?.Payload ?? new JObject()));
					var service = new ScriptObject();
					foreach (var pair in Resgrid.Model.Readiness.AssetLifecycleWorkflowPayload.Variables) service[pair.Variable] = ToScriptValue(assetPayload[pair.Property]);
					var assetId = assetPayload["AssetId"]?.Value<string>();
					service["url"] = string.IsNullOrWhiteSpace(assetId) ? string.Empty : $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/AssetLifecycle/Asset/{assetId}";
					scriptObject["asset_service"] = service;
					break;
				}
				case WorkflowTriggerEventType.FireImpairmentOpened:
				case WorkflowTriggerEventType.FireImpairmentThresholdExceeded:
				case WorkflowTriggerEventType.FireImpairmentRestored:
				case WorkflowTriggerEventType.FireWatchStarted:
				case WorkflowTriggerEventType.FireWatchRoundMissed:
				case WorkflowTriggerEventType.FireWatchClosed:
				{
					var fireEvent = TryDeserialize<RecordsWorkflowEvent>(eventPayloadJson);
					var firePayload = JObject.Parse(Resgrid.Model.FireProtection.FireProtectionWorkflowPayload.Routing(fireEvent?.Payload ?? new JObject()));
					var fireBaseUrl = (Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/');
					var impairmentTrigger = Resgrid.Model.FireProtection.FireProtectionWorkflowPayload.ImpairmentTriggers.Contains((int)eventType);
					var fire = new ScriptObject();
					foreach (var pair in impairmentTrigger ? Resgrid.Model.FireProtection.FireProtectionWorkflowPayload.ImpairmentVariables : Resgrid.Model.FireProtection.FireProtectionWorkflowPayload.WatchVariables)
						fire[pair.Variable] = ToScriptValue(firePayload[pair.Property]);
					var fireId = firePayload[impairmentTrigger ? "ImpairmentId" : "WatchId"]?.Value<string>();
					fire["url"] = string.IsNullOrWhiteSpace(fireId) ? string.Empty : $"{fireBaseUrl}/User/FireProtection/{(impairmentTrigger ? "Impairment" : "Watch")}/{fireId}";
					scriptObject[impairmentTrigger ? "impairment" : "fire_watch"] = fire;
					break;
				}
				case WorkflowTriggerEventType.AdminAssistFindingOpened:
				case WorkflowTriggerEventType.AdminAssistFindingResolved:
				case WorkflowTriggerEventType.AdminAssistFindingReopened:
				{
					var findingEvent = TryDeserialize<RecordsWorkflowEvent>(eventPayloadJson);
					var findingPayload = JObject.Parse(Resgrid.Model.AdminAssist.AdminAssistWorkflowPayload.Routing(findingEvent?.Payload ?? new JObject()));
					var finding = new ScriptObject();
					foreach (var pair in Resgrid.Model.AdminAssist.AdminAssistWorkflowPayload.Variables) finding[pair.Variable] = ToScriptValue(findingPayload[pair.Property]);
					finding["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/AdminAssist/Index";
					scriptObject["admin_assist"] = finding;
					break;
				}
				case WorkflowTriggerEventType.WorkOrderCreated:
				case WorkflowTriggerEventType.WorkOrderStatusChanged:
				case WorkflowTriggerEventType.WorkOrderAssigned:
				case WorkflowTriggerEventType.WorkOrderOverdue:
				case WorkflowTriggerEventType.WorkOrderSafetyHoldApplied:
				case WorkflowTriggerEventType.WorkOrderSafetyHoldReleased:
				case WorkflowTriggerEventType.WorkOrderRecurrenceChanged:
				case WorkflowTriggerEventType.WorkOrderThresholdReached:
				case WorkflowTriggerEventType.WorkOrderDeferred:
				case WorkflowTriggerEventType.WorkOrderPartChanged:
				case WorkflowTriggerEventType.WorkOrderApprovalChanged:
				case WorkflowTriggerEventType.WorkOrderSlaBreached:
				case WorkflowTriggerEventType.WorkOrderVendorChargeChanged:
				case WorkflowTriggerEventType.WorkOrderPolicyChanged:
				case WorkflowTriggerEventType.WorkOrderFailureReviewResolved:

				{
					var orderEvent = TryDeserialize<RecordsWorkflowEvent>(eventPayloadJson);
					var payload = orderEvent?.Payload ?? new JObject(); var order = new ScriptObject();
					foreach (var pair in Resgrid.Model.WorkOrders.WorkOrderWorkflowPayload.Variables) order[pair.Variable] = ToScriptValue(payload[pair.Property]);
					// A JSON null still yields a token, so route off the parsed identifier rather than token presence.
					// The routed identifiers are GUID text (WorkOrderWorkflowPayload.Routing); reading them as numbers threw for every real event.
					string RoutedId(string field) => payload[field]?.Type == JTokenType.String && Guid.TryParseExact(payload[field].Value<string>(), "D", out var routed) ? routed.ToString("D") : null;
					var policyId = RoutedId("PolicyId"); var routedOrderId = RoutedId("WorkOrderId"); var routedRecurrenceId = RoutedId("RecurrenceId");
					order["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/WorkOrders/{(policyId != null ? "Policy" : routedOrderId != null ? "Detail/" + routedOrderId : routedRecurrenceId != null ? "Recurrence/" + routedRecurrenceId : RoutedId("FailureIntentId") != null ? "FailureReview" : string.Empty)}";
					scriptObject["work_order"] = order;
					scriptObject["protection"] = new ScriptObject { ["is_redacted"] = true, ["redacted_fields"] = ToScriptValue(new JArray("Title")), ["catalog_version"] = Resgrid.Model.WorkOrders.WorkOrderTables.OperationsCatalogVersion };
					break;
				}
				case WorkflowTriggerEventType.ChecklistCompleted:
				case WorkflowTriggerEventType.ChecklistFailed:
                case WorkflowTriggerEventType.ChecklistMissed:
                case WorkflowTriggerEventType.ChecklistScheduleChanged:
                case WorkflowTriggerEventType.ChecklistOccurrenceSkipped:
				{
					var checklistEvent = TryDeserialize<RecordsWorkflowEvent>(eventPayloadJson);
					var payload = checklistEvent?.Payload ?? new JObject();
					var checklist = new ScriptObject();
					foreach (var pair in new[] { ("completion_id", "CompletionId"), ("definition_id", "DefinitionId"), ("version_id", "VersionId"), ("target_type", "TargetType"), ("target_id", "TargetId"), ("score", "Score"), ("passed", "Passed"), ("item_id", "ItemId"), ("schedule_id", "ScheduleId"), ("occurrence_id", "OccurrenceId"), ("period_start_utc", "PeriodStartUtc"), ("window_end_utc", "WindowEndUtc"), ("state", "State"), ("is_active", "IsActive"), ("revision", "Revision") })
						checklist[pair.Item1] = ToScriptValue(payload[pair.Item2]);
					checklist["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/Checklists/" + (payload["ScheduleId"] == null ? $"CompletionDetail/{(string)payload["CompletionId"]}" : "Due");
					scriptObject["checklist"] = checklist;
					scriptObject["protection"] = new ScriptObject
					{
						["is_redacted"] = payload["is_redacted"]?.Value<bool>() == true,
						["redacted_fields"] = ToScriptValue(payload["redacted_fields"] ?? new JArray()),
						["catalog_version"] = payload["catalog_version"]?.Value<int>() ?? 0
					};
					break;
				}
				case WorkflowTriggerEventType.RecordCreated:
				case WorkflowTriggerEventType.RecordSubmittedForReview:
				case WorkflowTriggerEventType.RecordReturnedForCorrection:
				case WorkflowTriggerEventType.RecordFinalized:
				case WorkflowTriggerEventType.RecordAmended:
				case WorkflowTriggerEventType.RecordVoided:
				case WorkflowTriggerEventType.RecordCancelled:
				case WorkflowTriggerEventType.RecordSubmissionQueued:
				case WorkflowTriggerEventType.RecordSubmissionAccepted:
				case WorkflowTriggerEventType.RecordSubmissionRejected:
				case WorkflowTriggerEventType.RecordSubmissionFailed:
				case WorkflowTriggerEventType.RecordOverdue:
				case WorkflowTriggerEventType.RecordApproved:
				case WorkflowTriggerEventType.RecordDefinitionPublished:
				case WorkflowTriggerEventType.RecordDefinitionRetired:
				case WorkflowTriggerEventType.RecordAttachmentAdded:
				case WorkflowTriggerEventType.RecordDisclosureRequested:
				case WorkflowTriggerEventType.RecordDisclosureProduced:
				case WorkflowTriggerEventType.RecordDisclosureReleased:
				case WorkflowTriggerEventType.RecordDisclosureClosed:
				case WorkflowTriggerEventType.RecordLegalHoldPlaced:
				case WorkflowTriggerEventType.RecordLegalHoldReleased:
				case WorkflowTriggerEventType.RecordEvidenceCaptured:
				case WorkflowTriggerEventType.RecordPurged:
				case WorkflowTriggerEventType.RecordExportScheduled:
				case WorkflowTriggerEventType.RecordInspectionCompleted:
				case WorkflowTriggerEventType.RecordViolationOverdue:
				case WorkflowTriggerEventType.RecordPermitExpiring:
				{
					// Records (RMS): the payload is the outbox snapshot carried by RecordsWorkflowEvent; it is never
					// rehydrated from current record state, so a retry sees exactly what the original run saw.
					var evt = TryDeserialize<RecordsWorkflowEvent>(eventPayloadJson);
					if (evt != null)
						triggeringUserId = MapRecordsEventVariables(scriptObject, evt);
					break;
				}
			}

			// Incident Back Office triggers carry flat dotted variables (plan §13.7); nest the catalogued ones for the template.
			if (Resgrid.Model.IncidentLogistics.IncidentBackOfficeWorkflowPayload.IsIncident((int)eventType))
			{
				var incidentEvent = TryDeserialize<RecordsWorkflowEvent>(eventPayloadJson);
				var incidentPayload = incidentEvent?.Payload ?? new JObject();
				IncidentLogistics.IncidentWorkflowContext.Apply(scriptObject, eventType, (variable, _) => incidentPayload[variable] is JToken token ? ToScriptValue(token) : null);
			}

			await AddCommonUserVariablesAsync(scriptObject, departmentId, triggeringUserId);

			return scriptObject;
		}

		public IReadOnlyList<TemplateVariableDescriptor> GetVariableDescriptors(WorkflowTriggerEventType eventType)
		{
			return WorkflowTemplateVariableCatalog.GetVariableCatalog(eventType);
		}

		// ── Common Variable Mappers ───────────────────────────────────────────────────

		private static void AddCommonDepartmentVariables(ScriptObject obj, Department dept, string phoneNumber, DepartmentEmailBranding branding)
		{
			var d = new ScriptObject();
			d["id"] = dept?.DepartmentId ?? 0;
			d["name"] = dept?.Name ?? string.Empty;
			d["code"] = dept?.Code ?? string.Empty;
			d["type"] = dept?.DepartmentType ?? string.Empty;
			d["time_zone"] = dept?.TimeZone ?? string.Empty;
			d["use_24_hour_time"] = dept?.Use24HourTime ?? false;
			d["created_on"] = dept?.CreatedOn;
			d["phone_number"] = phoneNumber ?? string.Empty;

			// Department Profile identity (RMS plan section 4.10.1) for workflow email bodies. The logo URL is
			// gated by the same opt-in as the system emails, so a workflow author cannot leak a masthead the
			// department never enabled; the name and website are plain identity and always available.
			d["display_name"] = !string.IsNullOrWhiteSpace(branding?.DisplayName) ? branding.DisplayName : (dept?.Name ?? string.Empty);
			d["logo_url"] = branding != null && branding.Enabled ? (branding.LogoUrl ?? string.Empty) : string.Empty;
			d["website"] = branding?.Website ?? string.Empty;

			var addr = new ScriptObject();
			if (dept?.Address != null)
			{
				addr["street"] = dept.Address.Address1 ?? string.Empty;
				addr["city"] = dept.Address.City ?? string.Empty;
				addr["state"] = dept.Address.State ?? string.Empty;
				addr["postal_code"] = dept.Address.PostalCode ?? string.Empty;
				addr["country"] = dept.Address.Country ?? string.Empty;
				addr["full"] = dept.Address.FormatAddress() ?? string.Empty;
			}
			else
			{
				addr["street"] = string.Empty;
				addr["city"] = string.Empty;
				addr["state"] = string.Empty;
				addr["postal_code"] = string.Empty;
				addr["country"] = string.Empty;
				addr["full"] = string.Empty;
			}
			d["address"] = addr;
			obj["department"] = d;
		}

		private static void AddCommonTimestampVariables(ScriptObject obj, string timeZoneId)
		{
			var utcNow = DateTime.UtcNow;
			DateTime deptNow;
			try
			{
				// NodaTime tzdb (no ICU / OS tzdata). DHI runs in globalization-invariant mode where
				// TimeZoneInfo.FindSystemTimeZoneById can't map a Windows zone id (TimeZoneNotFoundException).
				// DateTimeHelpers.GetLocalDateTime resolves UTC -> department-local via the embedded tzdb.
				deptNow = string.IsNullOrWhiteSpace(timeZoneId)
					? utcNow
					: DateTimeHelpers.GetLocalDateTime(utcNow, timeZoneId);
			}
			catch
			{
				deptNow = utcNow;
			}

			var ts = new ScriptObject();
			ts["utc_now"] = utcNow;
			ts["department_now"] = deptNow;
			ts["date"] = deptNow.ToString("yyyy-MM-dd");
			ts["time"] = deptNow.ToString("HH:mm:ss");
			ts["day_of_week"] = deptNow.DayOfWeek.ToString();
			obj["timestamp"] = ts;
		}

		private static string MapIncidentVariables(ScriptObject obj, string eventPayloadJson)
		{
			JObject payload;
			try
			{
				payload = JObject.Parse(eventPayloadJson ?? "{}");
			}
			catch (JsonException)
			{
				payload = new JObject();
			}

			JToken Find(params string[] names)
			{
				foreach (var name in names)
				{
					if (payload.TryGetValue(name, StringComparison.OrdinalIgnoreCase, out var value))
						return value;
				}
				return null;
			}

			string Text(params string[] names) => Find(names)?.Type == JTokenType.Null ? null : Find(names)?.ToString();
			object Scalar(params string[] names)
			{
				var token = Find(names);
				return token == null || token.Type == JTokenType.Null ? null : ((JValue)token).Value;
			}

			var incident = new ScriptObject();
			incident["command_id"] = Text("IncidentCommandId");
			incident["call_id"] = Scalar("CallId") ?? 0;
			incident["department_id"] = Scalar("DepartmentId") ?? 0;
			incident["user_id"] = Text("EstablishedByUserId", "ToUserId", "UserId", "CreatedByUserId", "UploadedByUserId", "UpdatedByUserId", "RemovedByUserId");
			incident["name"] = Text("Name");
			incident["visibility"] = Scalar("Visibility") ?? 0;
			incident["note_id"] = Text("IncidentNoteId");
			incident["note_type"] = Scalar("NoteType") ?? 0;
			incident["title"] = Text("Title");
			incident["body"] = Text("Body");
			incident["containment_percent"] = Scalar("ContainmentPercent");
			incident["attachment_id"] = Text("IncidentAttachmentId");
			incident["file_name"] = Text("FileName");
			incident["content_type"] = Text("ContentType");
			incident["content_length"] = Scalar("ContentLength") ?? 0L;
			incident["sha256_hash"] = Text("Sha256Hash");
			incident["description"] = Text("Description");
			incident["action_plan"] = Text("ActionPlan");
			incident["latitude"] = Text("Latitude");
			incident["longitude"] = Text("Longitude");
			incident["enabled"] = Scalar("Enabled") ?? false;
			obj["incident"] = incident;

			return incident["user_id"]?.ToString();
		}

		private async Task AddCommonUserVariablesAsync(ScriptObject obj, int departmentId, string userId)
		{
			var u = new ScriptObject();
			// The user id comes from the event payload, which ValidateCondition takes from the caller: profile data is
			// only rendered for a member of the department being rendered, never for another department's user.
			if (!string.IsNullOrWhiteSpace(userId) && await _departmentsService.GetDepartmentMemberAsync(userId, departmentId) != null)
			{
				var profile = await _userProfileService.GetProfileByUserIdAsync(userId);

				// The identification number is department-scoped and protected (plan 5.1). Workflow
				// variables feed outbound email, SMS and webhooks with no reveal step, so a protected
				// department renders the placeholder rather than the number — and the legacy global
				// column is not consulted at all, since it answers for the wrong department.
				var sensitive = await _memberSensitiveDataService.GetByDepartmentAndUserAsync(departmentId, userId);
				u["id"] = userId;
				u["first_name"] = profile?.FirstName ?? string.Empty;
				u["last_name"] = profile?.LastName ?? string.Empty;
				u["full_name"] = profile?.FullName?.AsFirstNameLastName ?? string.Empty;
				u["email"] = profile?.MembershipEmail ?? string.Empty;
				u["mobile_number"] = profile?.MobileNumber ?? string.Empty;
				u["home_number"] = profile?.HomeNumber ?? string.Empty;
				u["identification_number"] = ProtectedDataEnvelope.SafeDisplay(sensitive?.IdentificationNumber) ?? string.Empty;
				u["username"] = string.Empty; // populated from IdentityUser if needed
				u["time_zone"] = profile?.TimeZone ?? string.Empty;
			}
			else
			{
				u["id"] = string.Empty;
				u["first_name"] = string.Empty;
				u["last_name"] = string.Empty;
				u["full_name"] = string.Empty;
				u["email"] = string.Empty;
				u["mobile_number"] = string.Empty;
				u["home_number"] = string.Empty;
				u["identification_number"] = string.Empty;
				u["username"] = string.Empty;
				u["time_zone"] = string.Empty;
			}
			obj["user"] = u;
		}

		// ── Event-Specific Mappers ────────────────────────────────────────────────────

		private async Task MapCallVariablesAsync(ScriptObject obj, Call call, int departmentId, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var c = new ScriptObject();
			c["id"] = call.CallId;
			c["number"] = call.Number ?? string.Empty;
			// ADP (plan section 8): workflows render these into outbound email/SMS/webhooks and run
			// UNATTENDED — no grant can exist here, so a protected department's cataloged values must
			// degrade to the REDACTED placeholder. Ciphertext must never reach a template, and the
			// system-generated call number stays plaintext as the safe identifier.
			c["name"] = ProtectedDataEnvelope.SafeDisplay(call.Name) ?? string.Empty;
			c["nature"] = ProtectedDataEnvelope.SafeDisplay(call.NatureOfCall) ?? string.Empty;
			c["notes"] = ProtectedDataEnvelope.SafeDisplay(call.Notes) ?? string.Empty;
			c["address"] = ProtectedDataEnvelope.SafeDisplay(call.Address) ?? string.Empty;
			c["geo_location"] = ProtectedDataEnvelope.SafeDisplay(call.GeoLocationData) ?? string.Empty;
			c["type"] = ProtectedDataEnvelope.SafeDisplay(call.Type) ?? string.Empty;
			c["incident_number"] = ProtectedDataEnvelope.SafeDisplay(call.IncidentNumber) ?? string.Empty;
			c["reference_number"] = ProtectedDataEnvelope.SafeDisplay(call.ReferenceNumber) ?? string.Empty;
			c["map_page"] = call.MapPage ?? string.Empty;
			c["priority"] = call.Priority;
			c["priority_text"] = call.GetPriorityText();
			c["is_critical"] = call.IsCritical;
			c["state"] = call.State;
			c["state_text"] = call.GetStateText();
			c["source"] = call.CallSource;
			c["external_id"] = ProtectedDataEnvelope.SafeDisplay(call.ExternalIdentifier) ?? string.Empty;
			c["logged_on"] = call.LoggedOn;
			c["closed_on"] = call.ClosedOn;
			c["completed_notes"] = ProtectedDataEnvelope.SafeDisplay(call.CompletedNotes) ?? string.Empty;
			c["contact_name"] = ProtectedDataEnvelope.SafeDisplay(call.ContactName) ?? string.Empty;
			c["contact_number"] = ProtectedDataEnvelope.SafeDisplay(call.ContactNumber) ?? string.Empty;
			c["w3w"] = ProtectedDataEnvelope.SafeDisplay(call.W3W) ?? string.Empty;
			c["dispatch_count"] = call.DispatchCount;
			c["dispatch_on"] = call.DispatchOn;
			c["form_data"] = ProtectedDataEnvelope.SafeDisplay(call.CallFormData) ?? string.Empty;
			// Structural, never protected: a condition may branch on it. The subject identifiers are deliberately absent
			// from call.*; they are only ever available as protected.call.subject_ids under an Active release.
			c["part2_consent_on_file"] = call.Part2ConsentOnFile;
			// P4 (round 7C): the determinant a protocol case reached as the call was saved, so a Call Added workflow can branch on it
			// (an override afterwards is CallDeterminantChanged, 254). The determinant only: never the case answers or an override reason.
			c["determinant"] = string.Join(", ", (call.Protocols ?? new List<CallProtocol>())
				.Where(p => p != null && !p.IsRemoved && !string.IsNullOrWhiteSpace(p.Determinant)).Select(p => p.Determinant.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
			c["is_deleted"] = call.IsDeleted;
			c["deleted_reason"] = ProtectedDataEnvelope.SafeDisplay(call.DeletedReason) ?? string.Empty;

			// ── Personnel dispatches ──────────────────────────────────────────────────
			// Pre-fetch all user profiles and group/role data needed for enrichment
			var dispatchUserIds = call.Dispatches != null
				? call.Dispatches.Where(d => !string.IsNullOrWhiteSpace(d.UserId)).Select(d => d.UserId).Distinct().ToList()
				: new List<string>();

			// Dispatch user ids come from the event payload, which ValidateCondition takes from the caller: only members
			// of the department being rendered are enriched, so another department's profile data is never loaded.
			if (dispatchUserIds.Count > 0)
			{
				var members = await _departmentsService.GetAllMembersForDepartmentIncludingDeletedAsync(departmentId) ?? new List<DepartmentMember>();
				var memberIds = new HashSet<string>(members.Where(m => !string.IsNullOrWhiteSpace(m.UserId)).Select(m => m.UserId), StringComparer.OrdinalIgnoreCase);
				dispatchUserIds = dispatchUserIds.Where(memberIds.Contains).ToList();
			}

			Dictionary<string, UserProfile> profileMap = new Dictionary<string, UserProfile>();
			IReadOnlyDictionary<string, DepartmentMemberSensitiveData> sensitiveByUser =
				new Dictionary<string, DepartmentMemberSensitiveData>();
			if (dispatchUserIds.Count > 0)
			{
				var profiles = await _userProfileService.GetSelectedUserProfilesAsync(dispatchUserIds);
				profileMap = profiles?.ToDictionary(p => p.UserId, p => p) ?? new Dictionary<string, UserProfile>();

				// Identification numbers are department-scoped and protected (plan 5.1); this context
				// has no reveal step, so they render as the placeholder for a protected department.
				sensitiveByUser = await _memberSensitiveDataService.GetResolvedForDepartmentAsync(departmentId, null, null);
			}

			// Pre-fetch department roles once (used for role-name enrichment below)
			List<PersonnelRole> allDeptRoles = dispatchUserIds.Count > 0
				? await _personnelRolesService.GetRolesForDepartmentAsync(departmentId) ?? new List<PersonnelRole>()
				: new List<PersonnelRole>();

			// Pre-fetch per-user group membership in parallel to avoid N+1
			Dictionary<string, DepartmentGroup> userGroupMap = new Dictionary<string, DepartmentGroup>();
			if (dispatchUserIds.Count > 0)
			{
				var groupTasks = dispatchUserIds.Select(uid =>
					_departmentGroupsService.GetGroupForUserAsync(uid, departmentId)
						.ContinueWith(t => (UserId: uid, Group: t.Result), TaskContinuationOptions.ExecuteSynchronously));
				var groupResults = await Task.WhenAll(groupTasks);
				foreach (var (uid, grp) in groupResults)
					if (grp != null)
						userGroupMap[uid] = grp;
			}

			// Pre-fetch per-user role assignments in parallel to avoid N+1
			Dictionary<string, List<PersonnelRole>> userRolesMap = new Dictionary<string, List<PersonnelRole>>();
			if (dispatchUserIds.Count > 0)
			{
				var roleTasks = dispatchUserIds.Select(uid =>
					_personnelRolesService.GetRolesForUserAsync(uid, departmentId)
						.ContinueWith(t => (UserId: uid, Roles: t.Result), TaskContinuationOptions.ExecuteSynchronously));
				var roleResults = await Task.WhenAll(roleTasks);
				foreach (var (uid, roles) in roleResults)
					userRolesMap[uid] = roles ?? new List<PersonnelRole>();
			}

			var dispatches = new ScriptArray();
			if (call.Dispatches != null)
			{
				foreach (var d in call.Dispatches)
				{
					var item = new ScriptObject();
					item["user_id"] = d.UserId ?? string.Empty;
					item["dispatch_count"] = d.DispatchCount;
					item["dispatched_on"] = d.DispatchedOn;

					// Enrich with profile data
					if (!string.IsNullOrWhiteSpace(d.UserId) && profileMap.TryGetValue(d.UserId, out var profile))
					{
						item["first_name"] = profile.FirstName ?? string.Empty;
						item["last_name"] = profile.LastName ?? string.Empty;
						item["full_name"] = profile.FullName?.AsFirstNameLastName ?? string.Empty;
						item["email"] = profile.MembershipEmail ?? string.Empty;
						item["mobile_number"] = profile.MobileNumber ?? string.Empty;
						item["identification_number"] = sensitiveByUser.TryGetValue(d.UserId, out var sensitive)
							? ProtectedDataEnvelope.SafeDisplay(sensitive.IdentificationNumber) ?? string.Empty
							: string.Empty;
					}
					else
					{
						item["first_name"] = string.Empty;
						item["last_name"] = string.Empty;
						item["full_name"] = string.Empty;
						item["email"] = string.Empty;
						item["mobile_number"] = string.Empty;
						item["identification_number"] = string.Empty;
					}

					// Enrich with group membership (synchronous lookup from preloaded map)
					if (!string.IsNullOrWhiteSpace(d.UserId) && userGroupMap.TryGetValue(d.UserId, out var userGroup))
					{
						item["group_id"] = userGroup.DepartmentGroupId;
						item["group_name"] = userGroup.Name ?? string.Empty;
					}
					else
					{
						item["group_id"] = 0;
						item["group_name"] = string.Empty;
					}

					// Enrich with role names (synchronous lookup from preloaded map)
					if (!string.IsNullOrWhiteSpace(d.UserId) && userRolesMap.TryGetValue(d.UserId, out var userRoles))
					{
						var roleNames = userRoles.Select(r => r.Name ?? string.Empty).ToList();
						item["role_names"] = string.Join(", ", roleNames);

						var roleArray = new ScriptArray();
						foreach (var roleName in roleNames)
							roleArray.Add(roleName);
						item["roles"] = roleArray;
					}
					else
					{
						item["role_names"] = string.Empty;
						item["roles"] = new ScriptArray();
					}

					dispatches.Add(item);
				}
			}
			c["dispatches"] = dispatches;

			// ── Unit dispatches ──────────────────────────────────────────────────────
			var unitDispatches = new ScriptArray();
			if (call.UnitDispatches != null)
			{
				foreach (var d in call.UnitDispatches)
				{
					var item = new ScriptObject();
					item["unit_id"] = d.UnitId;
					item["dispatch_count"] = d.DispatchCount;
					item["dispatched_on"] = d.DispatchedOn;

					// Resolve unit name – prefer navigation property, fall back to service lookup (the id comes from the
					// payload, so a unit of another department is never rendered)
					Unit unit = d.Unit;
					if (unit == null && d.UnitId > 0)
					{
						unit = await _unitsService.GetUnitByIdAsync(d.UnitId);
						if (unit != null && unit.DepartmentId != departmentId)
							unit = null;
					}

					item["unit_name"] = unit?.Name ?? string.Empty;
					item["unit_type"] = unit?.Type ?? string.Empty;
					item["vin"] = unit?.VIN ?? string.Empty;
					item["plate_number"] = unit?.PlateNumber ?? string.Empty;
					item["station_group_id"] = unit?.StationGroupId ?? 0;

					unitDispatches.Add(item);
				}
			}
			c["unit_dispatches"] = unitDispatches;

			// ── Group dispatches ──────────────────────────────────────────────────────
			var groupDispatches = new ScriptArray();
			if (call.GroupDispatches != null)
			{
				foreach (var d in call.GroupDispatches)
				{
					var item = new ScriptObject();
					item["group_id"] = d.DepartmentGroupId;
					item["dispatch_count"] = d.DispatchCount;
					item["dispatched_on"] = d.DispatchedOn;

					// Resolve group name – prefer navigation property, fall back to service lookup (another
					// department's group is never rendered)
					DepartmentGroup group = d.Group;
					if (group == null && d.DepartmentGroupId > 0)
					{
						group = await _departmentGroupsService.GetGroupByIdAsync(d.DepartmentGroupId);
						if (group != null && group.DepartmentId != departmentId)
							group = null;
					}

					item["group_name"] = group?.Name ?? string.Empty;
					item["group_type"] = group?.Type ?? 0;
					item["dispatch_email"] = group?.DispatchEmail ?? string.Empty;
					item["latitude"] = group?.Latitude ?? string.Empty;
					item["longitude"] = group?.Longitude ?? string.Empty;

					groupDispatches.Add(item);
				}
			}
			c["group_dispatches"] = groupDispatches;

			// ── Role dispatches ──────────────────────────────────────────────────────
			var roleDispatches = new ScriptArray();
			if (call.RoleDispatches != null)
			{
				foreach (var d in call.RoleDispatches)
				{
					var item = new ScriptObject();
					item["role_id"] = d.RoleId;
					item["dispatch_count"] = d.DispatchCount;
					item["dispatched_on"] = d.DispatchedOn;

					// Resolve role name – prefer navigation property, fall back to service lookup (another
					// department's role is never rendered)
					PersonnelRole role = d.Role;
					if (role == null && d.RoleId > 0)
					{
						role = await _personnelRolesService.GetRoleByIdAsync(d.RoleId);
						if (role != null && role.DepartmentId != departmentId)
							role = null;
					}

					item["role_name"] = role?.Name ?? string.Empty;
					item["role_description"] = role?.Description ?? string.Empty;

					roleDispatches.Add(item);
				}
			}
			c["role_dispatches"] = roleDispatches;

			// ── Call notes ──────────────────────────────────────────────────────
			var notesList = new ScriptArray();
			if (call.CallNotes != null)
			{
				foreach (var n in call.CallNotes)
				{
					var item = new ScriptObject();
					item["note"] = ProtectedDataEnvelope.SafeDisplay(n.Note) ?? string.Empty;
					item["source"] = n.Source.ToString();
					item["timestamp"] = n.Timestamp;
					item["user_id"] = n.UserId ?? string.Empty;
					notesList.Add(item);
				}
			}
			c["notes_list"] = notesList;

			// ── Contacts ──────────────────────────────────────────────────────
			var contacts = new ScriptArray();
			if (call.Contacts != null)
			{
				foreach (var ct in call.Contacts)
				{
					var item = new ScriptObject();
					item["contact_id"] = ct.ContactId ?? string.Empty;
					item["contact_type"] = ct.GetContactTypeName();
					contacts.Add(item);
				}
			}
			c["contacts"] = contacts;


			obj["call"] = c;
		}

		private static void MapUnitStatusVariables(ScriptObject obj, UnitState status, UnitState previousStatus)
		{
			var s = new ScriptObject();
			if (status != null)
			{
				s["id"] = status.UnitStateId;
				s["state"] = status.State;
				s["state_text"] = status.GetStatusText();
				s["timestamp"] = status.Timestamp;
				s["note"] = ProtectedDataEnvelope.SafeDisplay(status.Note) ?? string.Empty;
				s["latitude"] = status.Latitude;
				s["longitude"] = status.Longitude;
				s["destination_id"] = status.DestinationId;
			}
			obj["unit_status"] = s;

			var u = new ScriptObject();
			if (status?.Unit != null)
			{
				u["id"] = status.Unit.UnitId;
				u["name"] = status.Unit.Name ?? string.Empty;
				u["type"] = status.Unit.Type ?? string.Empty;
				u["vin"] = status.Unit.VIN ?? string.Empty;
				u["plate_number"] = status.Unit.PlateNumber ?? string.Empty;
				u["station_group_id"] = status.Unit.StationGroupId;
			}
			obj["unit"] = u;

			var ps = new ScriptObject();
			if (previousStatus != null)
			{
				ps["state"] = previousStatus.State;
				ps["state_text"] = previousStatus.GetStatusText();
				ps["timestamp"] = previousStatus.Timestamp;
			}
			obj["previous_unit_status"] = ps;
		}

		private static void MapStaffingVariables(ScriptObject obj, UserState staffing, UserState previous)
		{
			var s = new ScriptObject();
			if (staffing != null)
			{
				s["id"] = staffing.UserStateId;
				s["state"] = staffing.State;
				s["state_text"] = staffing.GetStaffingText();
				s["timestamp"] = staffing.Timestamp;
				s["note"] = staffing.Note ?? string.Empty;
			}
			obj["staffing"] = s;

			var ps = new ScriptObject();
			if (previous != null)
			{
				ps["state"] = previous.State;
				ps["state_text"] = previous.GetStaffingText();
				ps["timestamp"] = previous.Timestamp;
			}
			obj["previous_staffing"] = ps;
		}

		private static void MapPersonnelStatusVariables(ScriptObject obj, ActionLog status, ActionLog previous)
		{
			var s = new ScriptObject();
			if (status != null)
			{
				s["id"] = status.ActionLogId;
				s["action_type"] = status.ActionTypeId;
				s["action_text"] = status.GetActionText();
				s["timestamp"] = status.Timestamp;
				s["geo_location"] = ProtectedDataEnvelope.SafeDisplay(status.GeoLocationData) ?? string.Empty;
				s["destination_id"] = status.DestinationId;
				s["note"] = ProtectedDataEnvelope.SafeDisplay(status.Note) ?? string.Empty;
			}
			obj["status"] = s;

			var ps = new ScriptObject();
			if (previous != null)
			{
				ps["action_type"] = previous.ActionTypeId;
				ps["action_text"] = previous.GetActionText();
				ps["timestamp"] = previous.Timestamp;
			}
			obj["previous_status"] = ps;
		}

		private static void MapDocumentVariables(ScriptObject obj, Document doc)
		{
			var d = new ScriptObject();
			d["id"] = doc.DocumentId;
			d["name"] = doc.Name ?? string.Empty;
			d["category"] = doc.Category ?? string.Empty;
			d["description"] = doc.Description ?? string.Empty;
			d["type"] = doc.Type ?? string.Empty;
			d["filename"] = doc.Filename ?? string.Empty;
			d["admins_only"] = doc.AdminsOnly;
			d["added_on"] = doc.AddedOn;
			obj["document"] = d;
		}

		private static void MapNoteVariables(ScriptObject obj, Note note)
		{
			var n = new ScriptObject();
			n["id"] = note.NoteId;
			n["title"] = note.Title ?? string.Empty;
			n["body"] = note.Body ?? string.Empty;
			n["color"] = note.Color ?? string.Empty;
			n["category"] = note.Category ?? string.Empty;
			n["is_admin_only"] = note.IsAdminOnly;
			n["added_on"] = note.AddedOn;
			n["expires_on"] = note.ExpiresOn;
			obj["note"] = n;
		}

		private static void MapUnitVariables(ScriptObject obj, Unit unit)
		{
			var u = new ScriptObject();
			u["id"] = unit.UnitId;
			u["name"] = unit.Name ?? string.Empty;
			u["type"] = unit.Type ?? string.Empty;
			u["vin"] = unit.VIN ?? string.Empty;
			u["plate_number"] = unit.PlateNumber ?? string.Empty;
			u["station_group_id"] = unit.StationGroupId;
			u["four_wheel"] = unit.FourWheel;
			u["special_permit"] = unit.SpecialPermit;
			obj["unit"] = u;
		}

		private static void MapLogVariables(ScriptObject obj, Log log)
		{
			var l = new ScriptObject();
			l["id"] = log.LogId;
			l["narrative"] = log.Narrative ?? string.Empty;
			l["type"] = log.Type ?? string.Empty;
			l["log_type"] = log.LogType;
			l["external_id"] = log.ExternalId ?? string.Empty;
			l["initial_report"] = log.InitialReport ?? string.Empty;
			l["course"] = log.Course ?? string.Empty;
			l["course_code"] = log.CourseCode ?? string.Empty;
			l["instructors"] = log.Instructors ?? string.Empty;
			l["cause"] = log.Cause ?? string.Empty;
			l["contact_name"] = log.ContactName ?? string.Empty;
			l["contact_number"] = log.ContactNumber ?? string.Empty;
			l["location"] = log.Location ?? string.Empty;
			l["started_on"] = log.StartedOn;
			l["ended_on"] = log.EndedOn;
			l["logged_on"] = log.LoggedOn;
			l["other_agencies"] = log.OtherAgencies ?? string.Empty;
			l["other_units"] = log.OtherUnits ?? string.Empty;
			l["other_personnel"] = log.OtherPersonnel ?? string.Empty;
			l["call_id"] = log.CallId;
			obj["log"] = l;
		}

		private static void MapCalendarVariables(ScriptObject obj, CalendarItem item)
		{
			var c = new ScriptObject();
			c["id"] = item.CalendarItemId;
			c["title"] = item.Title ?? string.Empty;
			c["description"] = item.Description ?? string.Empty;
			c["location"] = item.Location ?? string.Empty;
			c["start"] = item.Start;
			c["end"] = item.End;
			c["is_all_day"] = item.IsAllDay;
			c["item_type"] = item.ItemType;
			c["signup_type"] = item.SignupType;
			c["is_public"] = item.Public;
			obj["calendar"] = c;
		}

		private static void MapShiftVariables(ScriptObject obj, Shift shift, string deptNumber)
		{
			var s = new ScriptObject();
			s["id"] = shift.ShiftId;
			s["name"] = shift.Name ?? string.Empty;
			s["code"] = shift.Code ?? string.Empty;
			s["schedule_type"] = shift.ScheduleType;
			s["assignment_type"] = shift.AssignmentType;
			s["color"] = shift.Color ?? string.Empty;
			s["start_day"] = shift.StartDay;
			s["start_time"] = shift.StartTime ?? string.Empty;
			s["end_time"] = shift.EndTime ?? string.Empty;
			s["hours"] = shift.Hours;
			s["department_number"] = deptNumber ?? string.Empty;
			obj["shift"] = s;
		}

		private static void MapResourceOrderVariables(ScriptObject obj, ResourceOrder order)
		{
			var o = new ScriptObject();
			o["id"] = order.ResourceOrderId;
			o["title"] = order.Title ?? string.Empty;
			o["incident_number"] = order.IncidentNumber ?? string.Empty;
			o["incident_name"] = order.IncidentName ?? string.Empty;
			o["incident_address"] = order.IncidentAddress ?? string.Empty;
			o["summary"] = order.Summary ?? string.Empty;
			o["open_date"] = order.OpenDate;
			o["needed_by"] = order.NeededBy;
			o["contact_name"] = order.ContactName ?? string.Empty;
			o["contact_number"] = order.ContactNumber ?? string.Empty;
			o["special_instructions"] = order.SpecialInstructions ?? string.Empty;
			o["meetup_location"] = order.MeetupLocation ?? string.Empty;
			o["financial_code"] = order.FinancialCode ?? string.Empty;
			obj["order"] = o;
		}

		private static void MapMessageVariables(ScriptObject obj, Message msg)
		{
			var m = new ScriptObject();
			m["id"] = msg.MessageId;
			m["subject"] = msg.Subject ?? string.Empty;
			m["body"] = msg.Body ?? string.Empty;
			m["is_broadcast"] = msg.IsBroadcast;
			m["sent_on"] = msg.SentOn;
			m["type"] = msg.Type;
			m["recipients"] = msg.Recipients ?? string.Empty;
			m["expire_on"] = msg.ExpireOn;
			obj["message"] = m;
		}

		private static void MapTrainingVariables(ScriptObject obj, Training training)
		{
			var t = new ScriptObject();
			t["id"] = training.TrainingId;
			t["name"] = training.Name ?? string.Empty;
			t["description"] = training.Description ?? string.Empty;
			t["training_text"] = training.TrainingText ?? string.Empty;
			t["minimum_score"] = training.MinimumScore;
			t["created_on"] = training.CreatedOn;
			t["to_be_completed_by"] = training.ToBeCompletedBy;
			obj["training"] = t;
		}

		private static void MapModernInventoryVariables(ScriptObject obj, RecordsWorkflowEvent evt, bool legacyAliases)
		{
			if (evt?.SchemaVersion != 1 || !Resgrid.Model.Inventories.InventoryWorkflowPayload.IsInventory(evt.Payload))
				throw new InvalidOperationException("The inventory workflow payload has an unsupported schema.");
			using var reader = new Newtonsoft.Json.JsonTextReader(new System.IO.StringReader(Resgrid.Model.Inventories.InventoryWorkflowPayload.Routing(evt.Payload))) { FloatParseHandling = Newtonsoft.Json.FloatParseHandling.Decimal };
			var payload = JObject.Load(reader);
			var inventory = new ScriptObject();
			foreach (var pair in Resgrid.Model.Inventories.InventoryWorkflowPayload.Variables) inventory[pair.Variable] = ToScriptValue(payload[pair.Property]);
			if (legacyAliases)
			{
				inventory["id"] = ToScriptValue(payload["TransactionId"]);
				inventory["type_name"] = ProtectedDataEnvelope.RedactionValue;
				inventory["type_description"] = ProtectedDataEnvelope.RedactionValue;
				inventory["unit_of_measure"] = string.Empty;
				inventory["batch"] = ProtectedDataEnvelope.RedactionValue;
				inventory["note"] = ProtectedDataEnvelope.RedactionValue;
				inventory["location"] = ToScriptValue(payload["ToLocationId"] ?? payload["FromLocationId"]);
				// Deprecated single-location aliases prefer the destination; transfers expose both sides in the modern variables.
				inventory["amount"] = ToScriptValue(payload["ToQuantityAfter"] ?? payload["FromQuantityAfter"]);
				inventory["previous_amount"] = ToScriptValue(payload["ToQuantityAfter"] != null ? payload["ToQuantityBefore"] : payload["FromQuantityBefore"]);
				inventory["timestamp"] = ToScriptValue(payload["OccurredOn"]) ?? evt.OccurredOn;
				inventory["group_id"] = 0;
			}
			obj["inventory"] = inventory;
			obj["event"] = new ScriptObject
			{
				["id"] = evt.EventId ?? string.Empty, ["name"] = evt.EventName ?? string.Empty, ["schema_version"] = evt.SchemaVersion,
				["occurred_on"] = evt.OccurredOn, ["correlation_id"] = evt.CorrelationId ?? string.Empty, ["causation_id"] = evt.CausationId ?? string.Empty,
				["sequence"] = evt.Sequence, ["is_replay"] = evt.IsReplay, ["origin_client"] = evt.OriginClient ?? RmsOriginClient.System.ToString()
			};
			obj["protection"] = new ScriptObject
			{
				["is_redacted"] = true, ["redacted_fields"] = ToScriptValue(payload["redacted_fields"]), ["catalog_version"] = ToScriptValue(payload["catalog_version"])
			};
		}

		private static void MapInventoryVariables(ScriptObject obj, Inventory inventory, double previousAmount)
		{
			var i = new ScriptObject();
			i["id"] = inventory.InventoryId;
			i["type_name"] = inventory.Type?.Type ?? string.Empty;
			i["type_description"] = inventory.Type?.Description ?? string.Empty;
			i["unit_of_measure"] = inventory.Type?.UnitOfMesasure ?? string.Empty;
			i["batch"] = inventory.Batch ?? string.Empty;
			i["note"] = inventory.Note ?? string.Empty;
			i["location"] = inventory.Location ?? string.Empty;
			i["amount"] = inventory.Amount;
			i["previous_amount"] = previousAmount;
			i["timestamp"] = inventory.TimeStamp;
			i["group_id"] = inventory.GroupId;
			obj["inventory"] = i;
		}

		private static int DaysUntil(DateTime? expiresOn)
			=> expiresOn.HasValue ? (int)(expiresOn.Value.Date - DateTime.UtcNow.Date).TotalDays : 0;

		private static void MapUnitCertificationVariables(ScriptObject obj, UnitCertification cert, string unitName, string typeCode, string typeName, int daysUntilExpiry)
		{
			// Catalog 27 (plan D2): Number is enveloped in a protected department and renders as the placeholder.
			var u = new ScriptObject();
			u["id"] = cert.UnitCertificationId;
			u["unit_id"] = cert.UnitId;
			u["unit_name"] = unitName ?? string.Empty;
			u["type_code"] = typeCode ?? string.Empty;
			u["type_name"] = typeName ?? string.Empty;
			u["number"] = ProtectedDataEnvelope.SafeDisplay(cert.Number) ?? string.Empty;
			u["issued_on"] = cert.IssuedOn;
			u["expires_on"] = cert.ExpiresOn;
			u["days_until_expiry"] = daysUntilExpiry;
			u["status"] = cert.Status;
			obj["unit_certification"] = u;
		}

		private static void MapCertificationVariables(ScriptObject obj, PersonnelCertification cert, int daysUntilExpiry, string typeCode = null, string typeName = null)
		{
			// Cataloged since v6 (plan 5.1). Workflow variables feed outbound email, SMS and
			// webhooks with no reveal step, so a protected department's certification renders as the
			// placeholder — an expiry reminder can still say a certification is due without naming
			// the licence number.
			var c = new ScriptObject();
			c["id"] = cert.PersonnelCertificationId;
			c["name"] = ProtectedDataEnvelope.SafeDisplay(cert.Name) ?? string.Empty;
			c["number"] = ProtectedDataEnvelope.SafeDisplay(cert.Number) ?? string.Empty;
			c["type"] = ProtectedDataEnvelope.SafeDisplay(cert.Type) ?? string.Empty;
			c["area"] = ProtectedDataEnvelope.SafeDisplay(cert.Area) ?? string.Empty;
			c["issued_by"] = ProtectedDataEnvelope.SafeDisplay(cert.IssuedBy) ?? string.Empty;
			c["expires_on"] = cert.ExpiresOn;
			c["received_on"] = cert.RecievedOn;
			c["days_until_expiry"] = daysUntilExpiry;
			c["type_code"] = typeCode ?? string.Empty;
			c["type_name"] = typeName ?? string.Empty;
			c["status"] = cert.Status;
			c["user_id"] = cert.UserId ?? string.Empty;
			obj["certification"] = c;
		}

		private static void MapGroupVariables(ScriptObject obj, DepartmentGroup group, string key)
		{
			var g = new ScriptObject();
			if (group != null)
			{
				g["id"] = group.DepartmentGroupId;
				g["name"] = group.Name ?? string.Empty;
				g["type"] = group.Type;
				g["dispatch_email"] = group.DispatchEmail ?? string.Empty;
				g["message_email"] = group.MessageEmail ?? string.Empty;
				g["latitude"] = group.Latitude ?? string.Empty;
				g["longitude"] = group.Longitude ?? string.Empty;
				g["what3words"] = group.What3Words ?? string.Empty;

				var addr = new ScriptObject();
				if (group.Address != null)
				{
					addr["street"] = group.Address.Address1 ?? string.Empty;
					addr["city"] = group.Address.City ?? string.Empty;
					addr["state"] = group.Address.State ?? string.Empty;
					addr["postal_code"] = group.Address.PostalCode ?? string.Empty;
					addr["country"] = group.Address.Country ?? string.Empty;
				}
				g["address"] = addr;
			}
			obj[key] = g;
		}

		// ── Records (RMS) ────────────────────────────────────────────────────────────────

		/// <summary>Maps event.*, record.* and record_change.* from the dispatched snapshot; returns the author as the triggering user.</summary>
		private static string MapRecordsEventVariables(ScriptObject obj, RecordsWorkflowEvent evt)
		{
			var e = new ScriptObject();
			e["id"] = evt.EventId ?? string.Empty;
			e["name"] = evt.EventName ?? string.Empty;
			e["schema_version"] = evt.SchemaVersion;
			e["occurred_on"] = evt.OccurredOn;
			e["correlation_id"] = evt.CorrelationId ?? string.Empty;
			e["causation_id"] = evt.CausationId ?? string.Empty;
			e["sequence"] = evt.Sequence;
			e["is_replay"] = evt.IsReplay;
			e["origin_client"] = evt.OriginClient ?? RmsOriginClient.System.ToString();
			obj["event"] = e;

			var payload = evt.Payload ?? new JObject();
			var recordToken = payload["record"] as JObject;
			var record = ToScriptObject(recordToken);
			var recordId = recordToken?["id"]?.Type == JTokenType.String ? (string)recordToken["id"] : null;
			var isIncident = recordToken?["kind"]?.Type == JTokenType.String && string.Equals((string)recordToken["kind"], "IncidentReport", StringComparison.Ordinal);
			record["url"] = string.IsNullOrWhiteSpace(recordId)
				? string.Empty
				: $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/{(isIncident ? "IncidentReports" : "Records")}/Details/{recordId}";
			obj["record"] = record;

			var change = ToScriptObject(payload["record_change"] as JObject);
			if (payload["extra"] is JObject extra)
			{
				// Transition-specific facts (e.g. the cancelled record's number_disposition) surface on record_change.
				foreach (var property in extra.Properties())
					change[property.Name] = ToScriptValue(property.Value);
			}
			obj["record_change"] = change;

			if (payload["review"] is JObject review)
				obj["review"] = ToScriptObject(review);

			if (payload["submission"] is JObject submission)
				obj["submission"] = ToScriptObject(submission);

			if (payload["obligation"] is JObject obligation)
				obj["obligation"] = ToScriptObject(obligation);

			// RMS-3e blocks (plan section 5.6): each is present only on the triggers that carry it.
			foreach (var name in new[] { "attachment", "disclosure", "legal_hold", "evidence", "purge", "export", "definition", "fields", "inspection", "violation", "permit" })
			{
				if (payload[name] is JObject block)
					obj[name] = ToScriptObject(block);
			}

			// protection.* is on every Records event since ADP catalog v10; older outbox rows carry none, so the
			// template sees the unprotected shape rather than a missing namespace.
			var protection = payload["protection"] as JObject;
			obj["protection"] = protection != null
				? ToScriptObject(protection)
				: new ScriptObject { ["is_protected"] = false, ["is_redacted"] = false, ["redacted_fields"] = new ScriptArray(), ["protected_catalog_version"] = 0 };

			return recordToken?["author_user_id"]?.Type == JTokenType.String ? (string)recordToken["author_user_id"] : null;
		}

		internal static ScriptObject ToScriptObject(JObject source)
		{
			var result = new ScriptObject();
			if (source == null)
				return result;

			foreach (var property in source.Properties())
				result[property.Name] = ToScriptValue(property.Value);

			return result;
		}

		internal static object ToScriptValue(JToken token)
		{
			if (token == null)
				return null;

			switch (token.Type)
			{
				case JTokenType.Null:
				case JTokenType.Undefined:
					return null;
				case JTokenType.Object:
					return ToScriptObject((JObject)token);
				case JTokenType.Array:
					var array = new ScriptArray();
					foreach (var item in (JArray)token)
						array.Add(ToScriptValue(item));
					return array;
				default:
					return ((JValue)token).Value;
			}
		}

		private static T TryDeserialize<T>(string json) where T : class
		{
			try { return string.IsNullOrWhiteSpace(json) ? null : JsonConvert.DeserializeObject<T>(json); }
			catch { return null; }
		}
	}
}

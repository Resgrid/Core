using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.Queue;
using Resgrid.Model.Helpers;

namespace Resgrid.Services
{
	public class NotificationService : INotificationService
	{
		private readonly IDepartmentNotificationRepository _departmentNotificationRepository;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUnitsService _unitsService;
		private readonly IUserStateService _userStateService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IActionLogsService _actionLogsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IUserProfileService _userProfileService;
		private readonly ICalendarService _calendarService;
		private readonly IDocumentsService _documentsService;
		private readonly INotesService _notesService;
		private readonly IWorkLogsService _workLogsService;
		private readonly IShiftsService _shiftsService;
		private readonly ICustomStateService _customStateService;

		public NotificationService(IDepartmentNotificationRepository departmentNotificationRepository, IDepartmentsService departmentsService,
			IUnitsService unitsService, IUserStateService userStateService, IDepartmentGroupsService departmentGroupsService, IActionLogsService actionLogsService,
			IPersonnelRolesService personnelRolesService, IUserProfileService userProfileService, ICalendarService calendarService, IDocumentsService documentsService,
			INotesService notesService, IWorkLogsService workLogsService, IShiftsService shiftsService, ICustomStateService customStateService)
		{
			_departmentNotificationRepository = departmentNotificationRepository;
			_departmentsService = departmentsService;
			_unitsService = unitsService;
			_userStateService = userStateService;
			_departmentGroupsService = departmentGroupsService;
			_actionLogsService = actionLogsService;
			_personnelRolesService = personnelRolesService;
			_userProfileService = userProfileService;
			_calendarService = calendarService;
			_documentsService = documentsService;
			_notesService = notesService;
			_workLogsService = workLogsService;
			_shiftsService = shiftsService;
			_customStateService = customStateService;
		}

		public async Task<List<DepartmentNotification>> GetAllAsync()
		{
			var items = await _departmentNotificationRepository.GetAllAsync();

			if (items != null && items.Any())
				return items.ToList();

			return new List<DepartmentNotification>();
		}

		public async Task<DepartmentNotification> SaveAsync(DepartmentNotification notification, CancellationToken cancellationToken = default(CancellationToken))
		{
			return await _departmentNotificationRepository.SaveOrUpdateAsync(notification, cancellationToken);
		}

		public async Task<List<DepartmentNotification>> GetNotificationsByDepartmentAsync(int departmentId)
		{
			var items = await _departmentNotificationRepository.GetAllByDepartmentIdAsync(departmentId);

			if (items != null && items.Any())
				return items.ToList();

			return new List<DepartmentNotification>();
		}

		public async Task<int> GetDepartmentIdForTypeAsync(NotificationItem ni)
		{
			switch ((EventTypes)ni.Type)
			{
				case EventTypes.PersonnelStaffingChanged:
					var state = await _userStateService.GetUserStateByIdAsync(ni.StateId);

					if (state != null)
					{
						var department = await _departmentsService.GetDepartmentByUserIdAsync(state.UserId, true);

						if (department != null)
							return department.DepartmentId;
						else
							return 0;
					}
					else
						return 0;
				case EventTypes.PersonnelStatusChanged:
					var status = await _actionLogsService.GetActionLogByIdAsync(ni.StateId);

					if (status != null)
					{
						var department = await _departmentsService.GetDepartmentByUserIdAsync(status.UserId, true);

						if (department != null)
							return department.DepartmentId;
						else
							return 0;
					}
					else
						return 0;
				case EventTypes.CalendarEventAdded:
					var cal = await _calendarService.GetCalendarItemByIdAsync(ni.ItemId);

					if (cal != null)
						return cal.DepartmentId;
					else
						return 0;
				case EventTypes.CalendarEventUpcoming:
					var calUp = await _calendarService.GetCalendarItemByIdAsync(ni.ItemId);

					if (calUp != null)
						return calUp.DepartmentId;
					else
						return 0;
				case EventTypes.CalendarEventUpdated:
					var calUpdate = await _calendarService.GetCalendarItemByIdAsync(ni.ItemId);

					if (calUpdate != null)
						return calUpdate.DepartmentId;
					else
						return 0;
				case EventTypes.DocumentAdded:
					var docAdded = await _documentsService.GetDocumentByIdAsync(ni.ItemId);

					if (docAdded != null)
						return docAdded.DepartmentId;
					else
						return 0;
				case EventTypes.LogAdded:
					var logAdded = await _workLogsService.GetWorkLogByIdAsync(ni.ItemId);

					if (logAdded != null)
						return logAdded.DepartmentId;
					else
						return 0;
				case EventTypes.NoteAdded:
					var noteAdded = await _notesService.GetNoteByIdAsync(ni.ItemId);

					if (noteAdded != null)
						return noteAdded.DepartmentId;
					else
						return 0;
				case EventTypes.ShiftCreated:
					var shiftCreated = await _shiftsService.GetShiftByIdAsync(ni.ItemId);

					if (shiftCreated != null)
						return shiftCreated.DepartmentId;
					else
						return 0;
				case EventTypes.ShiftDaysAdded:
					var shiftDaysAdded = await _shiftsService.GetShiftByIdAsync(ni.ItemId);

					if (shiftDaysAdded != null)
						return shiftDaysAdded.DepartmentId;
					else
						return 0;
				case EventTypes.ShiftUpdated:
					var shiftUpdated = await _shiftsService.GetShiftByIdAsync(ni.ItemId);

					if (shiftUpdated != null)
						return shiftUpdated.DepartmentId;
					else
						return 0;
				case EventTypes.UnitAdded:
					var unitAdded = await _unitsService.GetUnitByIdAsync(ni.UnitId);

					if (unitAdded != null)
						return unitAdded.DepartmentId;
					else
						return 0;
				case EventTypes.UnitStatusChanged:
					var unitStatusChanged = await _unitsService.GetUnitStateByIdAsync(ni.StateId);

					if (unitStatusChanged != null)
					{
						var unit = await _unitsService.GetUnitByIdAsync(unitStatusChanged.UnitId);

						if (unit != null)
							return unit.DepartmentId;
						else
							return 0;
					}
					else
						return 0;
			}

			return 0;
		}

		public async Task<List<ProcessedNotification>> ProcessNotificationsAsync(List<ProcessedNotification> notifications, List<DepartmentNotification> settings)
		{
			if (notifications == null || notifications.Count < 0)
				return null;

			//if (settings == null || settings.Count < 0)
			//	return null;

			var processNotifications = new List<ProcessedNotification>();

			foreach (var notification in notifications)
			{
				if (settings != null && settings.Any())
				{
					var typeSettings = settings.Where(x => x.EventType == (int)notification.Type);

					if (typeSettings != null && typeSettings.Any())
					{
						processNotifications.Add(notification);

						foreach (var setting in typeSettings)
						{
							if (await ValidateNotificationForProcessingAsync(notification, setting))
							{
								if (setting.Everyone) // Add Everyone
								{
									AddUsers(notification,
										(await _departmentsService.GetAllUsersForDepartment(notification.DepartmentId, true)).Select(x => x.UserId));
								}
								else if (setting.DepartmentAdmins) // Add Only Department Admins
								{
									AddUsers(notification,
										(await _departmentsService.GetAllAdminsForDepartmentAsync(notification.DepartmentId)).Select(x => x.UserId));
								}
								else if (setting.LockToGroup && EventOptions.GroupEvents.Contains(notification.Type))
								// We are locked to the source group
								{
									var group = await GetGroupForEventAsync(notification);
									if (group != null)
									{
										if (setting.SelectedGroupsAdminsOnly) // Only add source group admins
										{
											var usersInGroup = await _departmentGroupsService.GetAllAdminsForGroupAsync(group.DepartmentGroupId);

											if (usersInGroup != null)
											{
												foreach (var user in usersInGroup)
												{
													if (!notification.Users.Contains(user.UserId))
														notification.Users.Add(user.UserId);
												}
											}
										}
										else // Add source group users in selected roles
										{
											var usersInGroup = (await _departmentGroupsService.GetAllMembersForGroupAsync(group.DepartmentGroupId))
												.Select(x => x.UserId);
											// No role picked: nobody, rather than an error that also costs the other rules their recipients.
											var roles = (setting.RolesToNotify ?? String.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);

											foreach (var roleId in roles)
											{
												var usersInRole = await _personnelRolesService.GetAllMembersOfRoleAsync(int.Parse(roleId));

												if (usersInRole != null)
												{
													foreach (var user in usersInRole)
													{
														if (usersInGroup.Contains(user.UserId) && !notification.Users.Contains(user.UserId))
															notification.Users.Add(user.UserId);
													}
												}
											}
										}
									}
								}
								else // Run through users, Roles and groups
								{
									if (!String.IsNullOrWhiteSpace(setting.RolesToNotify))
									{
										var roles = setting.RolesToNotify.Split(char.Parse(","));
										foreach (var roleId in roles) // Add all users in Roles
										{
											var usersInRole = await _personnelRolesService.GetAllMembersOfRoleAsync(int.Parse(roleId));
											foreach (var user in usersInRole)
											{
												if (!notification.Users.Contains(user.UserId))
													notification.Users.Add(user.UserId);
											}
										}
									}

									if (!String.IsNullOrWhiteSpace(setting.UsersToNotify))
									{
										var users = setting.UsersToNotify.Split(char.Parse(","));
										if (users != null)
										{
											foreach (var userId in users) // Add all Users
											{
												if (!notification.Users.Contains(userId))
													notification.Users.Add(userId);
											}
										}
									}

									if (!String.IsNullOrWhiteSpace(setting.GroupsToNotify))
									{
										var groups = setting.GroupsToNotify.Split(char.Parse(","));
										if (groups != null)
										{
											foreach (var groupId in groups) // Add all users in Groups
											{
												if (setting.SelectedGroupsAdminsOnly) // Only add group admins
												{
													var usersInGroup = await _departmentGroupsService.GetAllAdminsForGroupAsync(int.Parse(groupId));

													if (usersInGroup != null)
													{
														foreach (var user in usersInGroup)
														{
															if (!notification.Users.Contains(user.UserId))
																notification.Users.Add(user.UserId);
														}
													}
												}
												else
												{
													var usersInGroup = await _departmentGroupsService.GetAllMembersForGroupAsync(int.Parse(groupId));

													if (usersInGroup != null)
													{
														foreach (var user in usersInGroup)
														{
															if (!notification.Users.Contains(user.UserId))
																notification.Users.Add(user.UserId);
														}
													}
												}
											}
										}
									}
								}
							}
						}
					}
				}

				if (notification.Type == EventTypes.CalendarEventAdded)
				{
					var calEvent = await _calendarService.GetCalendarItemByIdAsync(notification.ItemId);

					if (calEvent != null)
					{
						if (calEvent.ItemType == 0 && !String.IsNullOrWhiteSpace(calEvent.Entities)) // NONE: Notify based on entities
						{
							var items = calEvent.Entities.Split(char.Parse(","));

							if (items.Any(x => x.StartsWith("D:")))
							{
								notification.Users =
									(await _departmentsService.GetAllUsersForDepartment(notification.DepartmentId, true)).Select(x => x.UserId).ToList();
							}
							else
							{
								foreach (var val in items)
								{
									int groupId = 0;
									if (int.TryParse(val.Replace("G:", ""), out groupId))
									{
										var usersInGroup = await _departmentGroupsService.GetAllMembersForGroupAsync(groupId);

										if (usersInGroup != null)
										{
											foreach (var user in usersInGroup)
											{
												if (!notification.Users.Contains(user.UserId))
													notification.Users.Add(user.UserId);
											}
										}
									}
								}
							}
						}
						else if (calEvent.ItemType == 1) // ASSIGNED: Notify based on Required and Optional attendees
						{

						}
						else if (calEvent.ItemType == 1) // RSVP: Notify entire department
						{
							notification.Users =
								(await _departmentsService.GetAllUsersForDepartment(notification.DepartmentId, true)).Select(x => x.UserId).ToList();
						}
					}
				}
				else if (notification.Type == EventTypes.CalendarEventUpdated)
				{
					var calEvent = await _calendarService.GetCalendarItemByIdAsync(notification.ItemId);

					if (calEvent != null)
					{
						if (calEvent.ItemType == 0 && !String.IsNullOrWhiteSpace(calEvent.Entities)) // NONE: Notify based on entities
						{
							var items = calEvent.Entities.Split(char.Parse(","));

							if (items.Any(x => x.StartsWith("D:")))
							{
								notification.Users =
									(await _departmentsService.GetAllUsersForDepartment(notification.DepartmentId, true)).Select(x => x.UserId).ToList();
							}
							else
							{
								foreach (var val in items)
								{
									int groupId = 0;
									if (int.TryParse(val.Replace("G:", ""), out groupId))
									{
										var usersInGroup = await _departmentGroupsService.GetAllMembersForGroupAsync(groupId);

										if (usersInGroup != null)
										{
											foreach (var user in usersInGroup)
											{
												if (!notification.Users.Contains(user.UserId))
													notification.Users.Add(user.UserId);
											}
										}
									}
								}
							}
						}
						else if (calEvent.ItemType == 1) // ASSIGNED: Notify based on Required and Optional attendees
						{

						}
						else if (calEvent.ItemType == 1 && calEvent.Attendees != null && calEvent.Attendees.Any()) // RSVP: Notify people who've signed up
						{
							foreach (var attendee in calEvent.Attendees)
							{
								if (!notification.Users.Contains(attendee.UserId))
									notification.Users.Add(attendee.UserId);
							}
						}
					}
				}
			}

			return processNotifications;
		}

		/// <summary>Adds to the recipients the event already has: every matching rule counts, not only the last one.</summary>
		private static void AddUsers(ProcessedNotification notification, IEnumerable<string> userIds)
		{
			var known = new HashSet<string>(notification.Users.Where(x => x != null), StringComparer.OrdinalIgnoreCase);

			foreach (var userId in userIds)
			{
				if (!String.IsNullOrWhiteSpace(userId) && known.Add(userId))
					notification.Users.Add(userId);
			}
		}

		/// <summary>
		/// The unit type a rule is about, by name (units carry the name). The form stores the type's id; a value that is not one of the
		/// department's types is taken as the name itself.
		/// </summary>
		private async Task<string> GetRuleUnitTypeNameAsync(DepartmentNotification setting)
		{
			if (int.TryParse(setting.Data, out var unitTypeId))
			{
				var unitType = await _unitsService.GetUnitTypeByIdAsync(unitTypeId);

				if (unitType != null && unitType.DepartmentId == setting.DepartmentId && !String.IsNullOrWhiteSpace(unitType.Type))
					return unitType.Type;
			}

			return setting.Data;
		}

		public async Task<DepartmentGroup> GetGroupForEventAsync(ProcessedNotification notification)
		{
			//NotificationItem dynamicData = (NotificationItem)JsonConvert.DeserializeObject(data);
			NotificationItem dynamicData = ObjectSerialization.Deserialize<NotificationItem>(notification.Data);

			if (dynamicData != null)
			{
				if (notification.Type == EventTypes.UnitStatusChanged)
				{
					var unitEvent = await _unitsService.GetUnitStateByIdAsync(dynamicData.StateId);

					if (unitEvent != null)
					{
						return await _departmentGroupsService.GetGroupByIdAsync(unitEvent.Unit.StationGroupId.GetValueOrDefault());
					}
				}
				else if (notification.Type == EventTypes.UnitTypesInGroupAvailabilityAlert)
				{
					// The station of the unit whose change raised the alert, as the rule's own check reads it.
					var unitState = await _unitsService.GetUnitStateByIdAsync(dynamicData.StateId);
					var changedUnit = unitState != null ? await _unitsService.GetUnitByIdAsync(unitState.UnitId) : null;

					if (changedUnit?.StationGroupId > 0)
						return await _departmentGroupsService.GetGroupByIdAsync(changedUnit.StationGroupId.Value);
				}
				else if (notification.Type == EventTypes.PersonnelStaffingChanged || notification.Type == EventTypes.RolesInGroupAvailabilityAlert)
				{
					var userStaffing = await _userStateService.GetUserStateByIdAsync(dynamicData.StateId);

					if (userStaffing != null)
					{
						var group = await _departmentGroupsService.GetGroupForUserAsync(userStaffing.UserId, notification.DepartmentId);
						return group;
					}
				}
				else if (notification.Type == EventTypes.PersonnelStatusChanged)
				{
					var actionLog = await _actionLogsService.GetActionLogByIdAsync(dynamicData.StateId);

					if (actionLog != null)
					{
						var group = await _departmentGroupsService.GetGroupForUserAsync(actionLog.UserId, notification.DepartmentId);
						return group;
					}
				}
				else if (notification.Type == EventTypes.UserAssignedToGroup)
				{
					return await _departmentGroupsService.GetGroupByIdAsync(dynamicData.GroupId);
				}
				else if (notification.Type == EventTypes.CertificationExpiring || notification.Type == EventTypes.CertificationExpired || notification.Type == EventTypes.CertificationRoleRemoved)
				{
					// Phase D: the holder's group (plan D6 "notify the group admin the user is in").
					if (!string.IsNullOrWhiteSpace(dynamicData.UserId))
						return await _departmentGroupsService.GetGroupForUserAsync(dynamicData.UserId, notification.DepartmentId);
				}
				else if (notification.Type == EventTypes.UnitCertificationExpiring || notification.Type == EventTypes.UnitCertificationExpired)
				{
					// Phase D: the unit's station group.
					var unit = dynamicData.UnitId > 0 ? await _unitsService.GetUnitByIdAsync(dynamicData.UnitId) : null;
					if (unit?.StationGroupId > 0)
						return await _departmentGroupsService.GetGroupByIdAsync(unit.StationGroupId.Value);
				}
			}

			return null;
		}

		/// <summary>Phase D notification values are "{typeName}|{expiresOn yyyy-MM-dd}|{days}|{subject}" (OutboundEventProvider.CertValue).</summary>
		public async Task<string> RenderCertificationMessageAsync(ProcessedNotification notification)
		{
			var parts = (notification.Value ?? string.Empty).Split('|');
			var typeName = parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]) ? parts[0] : "Certification";
			var expires = parts.Length > 1 && DateTime.TryParseExact(parts[1], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed.ToString("yyyy-MM-dd") : null;
			var days = parts.Length > 2 && int.TryParse(parts[2], out var d) ? d : 0;
			var subject = parts.Length > 3 ? parts[3] : string.Empty;
			NotificationItem dynamicData = null;
			try { dynamicData = string.IsNullOrWhiteSpace(notification.Data) ? null : ObjectSerialization.Deserialize<NotificationItem>(notification.Data); }
			catch (Exception ex) { Logging.LogException(ex); }
			string holder = null;
			if (dynamicData != null && !string.IsNullOrWhiteSpace(dynamicData.UserId))
			{
				try
				{
					var profile = await _userProfileService.GetProfileByUserIdAsync(dynamicData.UserId);
					holder = profile?.FullName?.AsFirstNameLastName;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}
			holder = string.IsNullOrWhiteSpace(holder) ? "A member" : holder;
			var on = expires != null ? $" on {expires}" : string.Empty;

			switch (notification.Type)
			{
				case EventTypes.CertificationExpiring:
					return $"{typeName} certification for {holder} expires in {days} day{(days == 1 ? "" : "s")}{on}";
				case EventTypes.CertificationExpired:
					return $"{typeName} certification for {holder} expired{on}";
				case EventTypes.CertificationRoleRemoved:
					return $"{holder} was removed from the {subject} role: required {typeName} certification lapsed{on}";
				case EventTypes.UnitCertificationExpiring:
					return $"{typeName} for unit {subject} expires in {days} day{(days == 1 ? "" : "s")}{on}";
				case EventTypes.UnitCertificationExpired:
					return $"{typeName} for unit {subject} expired{on}";
			}
			return string.Empty;
		}

		/// <summary>True when a rule's stored status tokens mean "any status" (nothing, or -1).</summary>
		private static bool MatchesAnyStatus(string storedTokens)
		{
			var tokens = StatusMatch.Tokens(storedTokens);
			return tokens.Count == 0 || tokens.Any(StatusMatch.IsAny);
		}

		public async Task<bool> ValidateNotificationForProcessingAsync(ProcessedNotification notification, DepartmentNotification setting)
		{
			//dynamic dynamicData = JsonConvert.DeserializeObject(notification.Data);
			NotificationItem dynamicData = ObjectSerialization.Deserialize<NotificationItem>(notification.Data);

			switch (notification.Type)
			{
				case EventTypes.UnitStatusChanged:
					{
						// Empty Before/Current data means "Any": the post-Telerik UI posts "" for the default Any option, so
						// settings saved that way must still match every change. A "b{n}" token matches any status meaning n
						// (StatusMatch), built-in or custom, in any unit type's status set.
						var beforeAny = MatchesAnyStatus(setting.BeforeData);
						var currentAny = MatchesAnyStatus(setting.CurrentData);

						if (beforeAny && currentAny)
							return true;

						UnitState beforeState = null;
						UnitState currentState = await _unitsService.GetUnitStateByIdAsync(dynamicData.StateId);

						if (currentState != null)
						{
							var baseTypes = StatusMatch.UnitBaseTypes(await _customStateService.GetAllCustomStatesForDepartmentAsync(setting.DepartmentId));

							if (!beforeAny)
								beforeState = await _unitsService.GetLastUnitStateBeforeIdAsync(currentState.UnitId, currentState.UnitStateId);

							if ((currentAny || StatusMatch.MatchesAny(setting.CurrentData, currentState.State, baseTypes)) &&
								(beforeAny || (beforeState != null && StatusMatch.MatchesAny(setting.BeforeData, beforeState.State, baseTypes))))
								return true;
						}
					}
					break;
				case EventTypes.PersonnelStaffingChanged:
					{
						var beforeAny = MatchesAnyStatus(setting.BeforeData);
						var currentAny = MatchesAnyStatus(setting.CurrentData);

						if (beforeAny && currentAny)
							return true;

						UserState beforeState = null;
						UserState currentState = await _userStateService.GetUserStateByIdAsync((int)dynamicData.StateId);

						if (currentState != null)
						{
							var baseTypes = StatusMatch.StaffingBaseTypes(await _customStateService.GetAllCustomStatesForDepartmentAsync(setting.DepartmentId));

							if (!beforeAny)
								beforeState = await _userStateService.GetPreviousUserStateAsync(currentState.UserId, currentState.UserStateId);

							if ((currentAny || StatusMatch.MatchesAny(setting.CurrentData, currentState.State, baseTypes)) &&
								(beforeAny || (beforeState != null && StatusMatch.MatchesAny(setting.BeforeData, beforeState.State, baseTypes))))
								return true;
						}
					}
					break;
				case EventTypes.PersonnelStatusChanged:
					{
						var beforeAny = MatchesAnyStatus(setting.BeforeData);
						var currentAny = MatchesAnyStatus(setting.CurrentData);

						if (beforeAny && currentAny)
							return true;

						ActionLog beforeState = null;
						ActionLog currentState = await _actionLogsService.GetActionLogByIdAsync((int)dynamicData.StateId);

						if (currentState != null)
						{
							var baseTypes = StatusMatch.PersonnelBaseTypes(await _customStateService.GetAllCustomStatesForDepartmentAsync(setting.DepartmentId));

							if (!beforeAny)
								beforeState = await _actionLogsService.GetPreviousActionLogAsync(currentState.UserId, currentState.ActionLogId);

							if ((currentAny || StatusMatch.MatchesAny(setting.CurrentData, currentState.ActionTypeId, baseTypes)) &&
								(beforeAny || (beforeState != null && StatusMatch.MatchesAny(setting.BeforeData, beforeState.ActionTypeId, baseTypes))))
								return true;
						}
					}
					break;
				case EventTypes.RolesInGroupAvailabilityAlert:
					if (!String.IsNullOrWhiteSpace(setting.CurrentData) && !String.IsNullOrWhiteSpace(setting.Data))
					{
						int count = 0;
						var userStateChanged = await _userStateService.GetUserStateByIdAsync((int)dynamicData.StateId);
						var usersInRole = await _personnelRolesService.GetAllMembersOfRoleAsync(int.Parse(setting.Data));
						var group = await _departmentGroupsService.GetGroupForUserAsync(userStateChanged.UserId, notification.DepartmentId);

						if (group == null || group.Members == null || !group.Members.Any())
							return false;

						var acceptableStaffingLevels = setting.CurrentData.Split(char.Parse(","));

						if (usersInRole != null && !usersInRole.Any())
							return false;

						var staffingLevels = await _userStateService.GetLatestStatesForDepartmentAsync(setting.DepartmentId);
						var staffingBaseTypes = StatusMatch.StaffingBaseTypes(await _customStateService.GetAllCustomStatesForDepartmentAsync(setting.DepartmentId));

						if (staffingLevels != null && staffingLevels.Any())
						{
							foreach (var user in usersInRole)
							{
								var currentState = staffingLevels.FirstOrDefault(x => x.UserId == user.UserId);

								if (currentState != null && StatusMatch.MatchesAny(setting.CurrentData, currentState.State, staffingBaseTypes) &&
										group.Members.Any(x => x.UserId == user.UserId))
									count++;
							}

							if (count <= setting.LowerLimit)
							{
								notification.PersonnelRoleTargeted = int.Parse(setting.Data);
								if (!notification.PersonnelRolesTargeted.Contains(notification.PersonnelRoleTargeted))
									notification.PersonnelRolesTargeted.Add(notification.PersonnelRoleTargeted);
								return true;
							}
						}
						else
						{
							return false;
						}
					}
					else
					{
						return false;
					}
					break;
				case EventTypes.RolesInDepartmentAvailabilityAlert:
					if (!String.IsNullOrWhiteSpace(setting.CurrentData) && !String.IsNullOrWhiteSpace(setting.Data))
					{
						int count = 0;
						var usersInRole = await _personnelRolesService.GetAllMembersOfRoleAsync(int.Parse(setting.Data));
						var acceptableStaffingLevels = setting.CurrentData.Split(char.Parse(","));

						if (usersInRole != null && !usersInRole.Any())
							return false;

						var staffingLevels = await _userStateService.GetLatestStatesForDepartmentAsync(setting.DepartmentId);
						var staffingBaseTypes = StatusMatch.StaffingBaseTypes(await _customStateService.GetAllCustomStatesForDepartmentAsync(setting.DepartmentId));

						if (staffingLevels != null && staffingLevels.Any())
						{
							foreach (var user in usersInRole)
							{
								var currentState = staffingLevels.FirstOrDefault(x => x.UserId == user.UserId);

								if (currentState != null && StatusMatch.MatchesAny(setting.CurrentData, currentState.State, staffingBaseTypes))
									count++;
							}

							if (count <= setting.LowerLimit)
							{
								notification.PersonnelRoleTargeted = int.Parse(setting.Data);
								if (!notification.PersonnelRolesTargeted.Contains(notification.PersonnelRoleTargeted))
									notification.PersonnelRolesTargeted.Add(notification.PersonnelRoleTargeted);
								return true;
							}
						}
						else
						{
							return false;
						}
					}
					else
					{
						return false;
					}
					break;
				case EventTypes.UnitTypesInGroupAvailabilityAlert:
					if (!String.IsNullOrWhiteSpace(setting.CurrentData) && !String.IsNullOrWhiteSpace(setting.Data))
					{
						int count = 0;
						var currentUnitState = await _unitsService.GetUnitStateByIdAsync((int)dynamicData.StateId);
						var unitTypeName = await GetRuleUnitTypeNameAsync(setting);
						var unitsForType = await _unitsService.GetAllUnitsForTypeAsync(setting.DepartmentId, unitTypeName);
						var unitForEvent = await _unitsService.GetUnitByIdAsync(currentUnitState.UnitId);

						if (unitForEvent?.StationGroupId == null)
							return false;

						var acceptableUnitStates = setting.CurrentData.Split(char.Parse(","));
						var unitsInGroup = await _unitsService.GetAllUnitsForGroupAsync(unitForEvent.StationGroupId.Value);

						if (unitsForType != null && !unitsForType.Any())
							return false;

						// A change of some other type's unit cannot have lowered this count: without this every such change repeats the alert.
						if (dynamicData.UnitId > 0 && !unitsForType.Any(x => x.UnitId == dynamicData.UnitId))
							return false;

						var staffingLevels = await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(setting.DepartmentId);
						var unitBaseTypes = StatusMatch.UnitBaseTypes(await _customStateService.GetAllCustomStatesForDepartmentAsync(setting.DepartmentId));

						foreach (var unit in unitsForType)
						{
							var currentState = staffingLevels.FirstOrDefault(x => x.UnitId == unit.UnitId);

							if (currentState != null && StatusMatch.MatchesAny(setting.CurrentData, currentState.State, unitBaseTypes) && unitsInGroup.Any(x => x.UnitId == unit.UnitId))
								count++;
						}

						if (count <= setting.LowerLimit)
						{
							notification.UnitTypeTargeted = unitTypeName;
							if (!notification.UnitTypesTargeted.Contains(unitTypeName))
								notification.UnitTypesTargeted.Add(unitTypeName);
							return true;
						}
					}
					else
					{
						return false;
					}
					break;
				case EventTypes.UnitTypesInDepartmentAvailabilityAlert:
					if (!String.IsNullOrWhiteSpace(setting.CurrentData) && !String.IsNullOrWhiteSpace(setting.Data))
					{
						int count = 0;
						var unitTypeName = await GetRuleUnitTypeNameAsync(setting);
						var unitsForType = await _unitsService.GetAllUnitsForTypeAsync(setting.DepartmentId, unitTypeName);
						var acceptableUnitStates = setting.CurrentData.Split(char.Parse(","));

						if (unitsForType != null && !unitsForType.Any())
							return false;

						// A change of some other type's unit cannot have lowered this count: without this every such change repeats the alert.
						if (dynamicData.UnitId > 0 && !unitsForType.Any(x => x.UnitId == dynamicData.UnitId))
							return false;

						var staffingLevels = await _unitsService.GetAllLatestStatusForUnitsByDepartmentIdAsync(setting.DepartmentId);
						var unitBaseTypes = StatusMatch.UnitBaseTypes(await _customStateService.GetAllCustomStatesForDepartmentAsync(setting.DepartmentId));

						foreach (var unit in unitsForType)
						{
							var currentState = staffingLevels.FirstOrDefault(x => x.UnitId == unit.UnitId);

							if (currentState != null && StatusMatch.MatchesAny(setting.CurrentData, currentState.State, unitBaseTypes))
								count++;
						}

						if (count <= setting.LowerLimit)
						{
							notification.UnitTypeTargeted = unitTypeName;
							if (!notification.UnitTypesTargeted.Contains(unitTypeName))
								notification.UnitTypesTargeted.Add(unitTypeName);
							return true;
						}
					}
					else
					{
						return false;
					}
					break;
				default:
					return true;
			}

			return false;
		}

		public bool AllowToSendViaSms(EventTypes type)
		{
			switch (type)
			{
				case EventTypes.UnitStatusChanged:
					return false;
				case EventTypes.PersonnelStaffingChanged:
					return false;
				case EventTypes.PersonnelStatusChanged:
					return false;
				case EventTypes.UserCreated:
					return false;
				case EventTypes.UserAssignedToGroup:
					return false;
				case EventTypes.DocumentAdded:
					return false;
				case EventTypes.NoteAdded:
					return false;
				case EventTypes.UnitAdded:
					return false;
				case EventTypes.LogAdded:
					return false;
				case EventTypes.DepartmentSettingsChanged:
					return false;
				default:
					return true;
			}
		}

		/// <summary>The names of the roles whose rules matched, or null when none can be read.</summary>
		private async Task<string> GetTargetedRoleNamesAsync(ProcessedNotification notification)
		{
			var roleIds = notification.PersonnelRolesTargeted.Any() ? notification.PersonnelRolesTargeted : new List<int> { notification.PersonnelRoleTargeted };
			var names = new List<string>();

			foreach (var roleId in roleIds)
			{
				var role = await _personnelRolesService.GetRoleByIdAsync(roleId);

				if (role != null)
					names.Add(role.Name);
			}

			return names.Any() ? String.Join(", ", names) : null;
		}

		public async Task<string> GetMessageForTypeAsync(ProcessedNotification notification)
		{
			try
			{
				NotificationItem data = ObjectSerialization.Deserialize<NotificationItem>(notification.Data);

				switch (notification.Type)
				{
					case EventTypes.UnitStatusChanged:
						var unitEvent = await _unitsService.GetUnitStateByIdAsync((int)data.StateId);
						var unitStatus = await _customStateService.GetCustomUnitStateAsync(unitEvent);

						if (unitEvent != null && unitEvent.Unit != null && unitStatus != null)
							return String.Format("Unit {0} is now {1}", unitEvent.Unit.Name, unitStatus.ButtonText);
						else if (unitEvent != null && unitStatus != null)
							return String.Format("A Unit's status is now {0}", unitStatus.ButtonText);
						else if (unitEvent != null)
							return String.Format("{0} status has changed", unitEvent.Unit.Name);
						else
							return String.Empty;
					case EventTypes.PersonnelStaffingChanged:
						var userStaffing = await _userStateService.GetUserStateByIdAsync((int)data.StateId);

						if (userStaffing != null)
						{
							var userProfile = await _userProfileService.GetProfileByUserIdAsync(userStaffing.UserId);
							var userStaffingText = await _customStateService.GetCustomPersonnelStaffingAsync(data.DepartmentId, userStaffing);

							if (userProfile != null && userStaffingText != null)
								return String.Format("{0} staffing is now {1}", userProfile.FullName.AsFirstNameLastName, userStaffingText.ButtonText);
							else
								return String.Empty;
						}
						else
							return String.Empty;
					case EventTypes.PersonnelStatusChanged:
						var actionLog = await _actionLogsService.GetActionLogByIdAsync(data.StateId);

						UserProfile profile = null;
						if (actionLog != null)
							profile = await _userProfileService.GetProfileByUserIdAsync(actionLog.UserId);
						else if (data.UserId != String.Empty)
							profile = await _userProfileService.GetProfileByUserIdAsync(data.UserId);

						var userStatusText = await _customStateService.GetCustomPersonnelStatusAsync(data.DepartmentId, actionLog);

						if (profile != null && userStatusText != null)
							return String.Format("{0} status is now {1}", profile.FullName.AsFirstNameLastName, userStatusText.ButtonText);
						else if (profile != null)
							return String.Format("{0} status has changed", profile.FullName.AsFirstNameLastName);

						return String.Empty;
					case EventTypes.UserCreated:
						var newUserprofile = await _userProfileService.GetProfileByUserIdAsync(data.UserId);

						if (newUserprofile != null)
							return String.Format("{0} has been added to your department", newUserprofile.FullName.AsFirstNameLastName);
						else
							return "A new user has been added to your department";
					case EventTypes.UserAssignedToGroup:

						UserProfile groupUserprofile = null;
						try
						{
							if (data.UserId != String.Empty)
								groupUserprofile = await _userProfileService.GetProfileByUserIdAsync(data.UserId);
						}
						catch { }

						DepartmentGroup newGroup = null;
						try
						{
							if (data.GroupId != 0)
								newGroup = await _departmentGroupsService.GetGroupByIdAsync((int)data.GroupId, false);
						}
						catch { }

						if (groupUserprofile != null && newGroup != null)
							return String.Format("{0} has been assigned to group {1}", groupUserprofile.FullName.AsFirstNameLastName, newGroup.Name);
						else if (groupUserprofile != null && newGroup == null)
							return String.Format("{0} has been assigned to group", groupUserprofile.FullName.AsFirstNameLastName);
						else if (newGroup != null && groupUserprofile == null)
							return String.Format("A user has been assigned to group {0}", newGroup.Name);
						else
							return String.Format("A has been assigned to a group");
					case EventTypes.CalendarEventUpcoming:
						var calandarItem = await _calendarService.GetCalendarItemByIdAsync((int)data.ItemId);
						return String.Format("Event {0} is upcoming", calandarItem.Title);
					case EventTypes.DocumentAdded:
						var document = await _documentsService.GetDocumentByIdAsync((int)data.ItemId);
						return String.Format("Document {0} has been added", document.Name);
					case EventTypes.NoteAdded:
						var note = await _notesService.GetNoteByIdAsync((int)data.ItemId);

						if (note != null)
							return String.Format("Message {0} has been added", note.Title);

						break;
					case EventTypes.UnitAdded:
						var unit = await _unitsService.GetUnitByIdAsync((int)data.UnitId);
						return String.Format("Unit {0} has been added", unit.Name);
					case EventTypes.LogAdded:
						var log = await _workLogsService.GetWorkLogByIdAsync((int)data.ItemId);

						if (log != null)
						{
							var logUserProfile = await _userProfileService.GetProfileByUserIdAsync(log.LoggedByUserId);
							return String.Format("{0} created log {1}", logUserProfile.FullName.AsFirstNameLastName, log.LogId);
						}
						else
						{
							return String.Format("A new log was created");
						}
					case EventTypes.DepartmentSettingsChanged:
						return String.Format("Settings have been updated for your department");
					case EventTypes.RolesInGroupAvailabilityAlert:

						var userStateChanged = await _userStateService.GetUserStateByIdAsync(int.Parse(notification.Value));
						var roleForGroup = await GetTargetedRoleNamesAsync(notification);
						var groupForRole = await _departmentGroupsService.GetGroupForUserAsync(userStateChanged.UserId, notification.DepartmentId);
						// TODO: Check this
						if (roleForGroup != null && groupForRole != null)
							return String.Format("Availability for role {0} in group {1} is at or below the lower limit", roleForGroup, groupForRole.Name);

						return "Availability for a role is at or below the lower limit";
					case EventTypes.RolesInDepartmentAvailabilityAlert:
						if (notification != null)
						{
							var roleForDep = await GetTargetedRoleNamesAsync(notification);

							if (roleForDep != null)
								return String.Format("Availability for role {0} for the department is at or below the lower limit", roleForDep);
						}
						break;
					case EventTypes.UnitTypesInGroupAvailabilityAlert:
						if (data.UnitId != 0)
						{
							var unitForGroup = await _unitsService.GetUnitByIdAsync(data.UnitId);

							if (unitForGroup != null && unitForGroup.StationGroupId.HasValue)
							{
								var groupForUnit = await _departmentGroupsService.GetGroupByIdAsync(unitForGroup.StationGroupId.Value);

								return String.Format("Availability for unit type {0} in group {1} is at or below the lower limit",
									notification.UnitTypesTargeted.Any() ? String.Join(", ", notification.UnitTypesTargeted) : unitForGroup.Type, groupForUnit.Name);
							}
						}
						return String.Empty;
					case EventTypes.UnitTypesInDepartmentAvailabilityAlert:
						return String.Format("Availability for unit type {0} for the department is at or below the lower limit",
							notification.UnitTypesTargeted.Any() ? String.Join(", ", notification.UnitTypesTargeted) : notification.UnitTypeTargeted);
					case EventTypes.CalendarEventAdded:
						var calEvent = await _calendarService.GetCalendarItemByIdAsync(notification.ItemId);
						var department = await _departmentsService.GetDepartmentByIdAsync(calEvent.DepartmentId);

						if (calEvent != null)
						{
							if (calEvent.ItemType == 0)
								if (calEvent.IsAllDay)
									return $"New Calendar Event {calEvent.Title} on {calEvent.Start.TimeConverter(department).ToShortDateString()}";
								else
									return $"New Calendar Event {calEvent.Title} on {calEvent.Start.TimeConverter(department).ToShortDateString()} at {calEvent.Start.TimeConverter(department).ToShortTimeString()}";
							else
								if (calEvent.IsAllDay)
								return $"New Calendar RSVP Event {calEvent.Title} on {calEvent.Start.TimeConverter(department).ToShortDateString()}";
							else
								return $"New Calendar RSVP Event {calEvent.Title} on {calEvent.Start.TimeConverter(department).ToShortDateString()} at {calEvent.Start.TimeConverter(department).ToShortTimeString()}";
						}
						else
							return String.Empty;
					case EventTypes.CalendarEventUpdated:
						var calUpdatedEvent = await _calendarService.GetCalendarItemByIdAsync(notification.ItemId);
						var calUpdatedEventDepartment = await _departmentsService.GetDepartmentByIdAsync(calUpdatedEvent.DepartmentId);

						if (calUpdatedEvent != null)
							return $"Calendar Event {calUpdatedEvent.Title} on {calUpdatedEvent.Start.TimeConverter(calUpdatedEventDepartment).ToShortDateString()} has changed";
						else
							return String.Empty;
					case EventTypes.CertificationExpiring:
					case EventTypes.CertificationExpired:
					case EventTypes.CertificationRoleRemoved:
					case EventTypes.UnitCertificationExpiring:
					case EventTypes.UnitCertificationExpired:
						return await RenderCertificationMessageAsync(notification);
					default:
						throw new ArgumentOutOfRangeException("type");
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, extraMessage: notification.Data);
				return String.Empty;
			}

			return String.Empty;
		}

		public async Task<bool> DeleteDepartmentNotificationByIdAsync(int notificationId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var notification = await
				_departmentNotificationRepository.GetByIdAsync(notificationId);

			if (notification != null)
			{
				return await _departmentNotificationRepository.DeleteAsync(notification, cancellationToken);
			}

			return false;
		}
	}
}

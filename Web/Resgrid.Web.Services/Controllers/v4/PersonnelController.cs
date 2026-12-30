using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Web.Services.Models.v4.Forms;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Personnel;
using Resgrid.Web.Services.Models.v4.UserDefinedFields;
using Resgrid.Model;
using Resgrid.Model.Identity;
using System;
using Resgrid.Model.Helpers;
using System.Web;
using Resgrid.Framework;
using Resgrid.Web.Helpers;
using System.Reflection.Metadata.Ecma335;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Operations to perform against personnel in a department
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class PersonnelController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private readonly IUsersService _usersService;
		private readonly IActionLogsService _actionLogsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUserProfileService _userProfileService;
		private readonly IDepartmentMemberSensitiveDataService _memberSensitiveDataService;
		private readonly IUserStateService _userStateService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly Model.Services.IAuthorizationService _authorizationService;
		private readonly ICustomStateService _customStateService;
		private readonly IUserDefinedFieldsService _userDefinedFieldsService;
		private readonly StatusDestinationNames _destinationNames;

		public PersonnelController(
			IUsersService usersService,
			IActionLogsService actionLogsService,
			IDepartmentsService departmentsService,
			IUserProfileService userProfileService,
			IDepartmentMemberSensitiveDataService memberSensitiveDataService,
			IUserStateService userStateService,
			IDepartmentGroupsService departmentGroupsService,
			IPersonnelRolesService personnelRolesService,
			IDepartmentSettingsService departmentSettingsService,
			Model.Services.IAuthorizationService authorizationService,
			ICustomStateService customStateService,
			IUserDefinedFieldsService userDefinedFieldsService,
			ICallsService callsService,
			IDispatchScopeService dispatchScopeService,
			IMappingService mappingService
			)
		{
			_destinationNames = new StatusDestinationNames(callsService, dispatchScopeService, departmentGroupsService, mappingService);
			_usersService = usersService;
			_actionLogsService = actionLogsService;
			_departmentsService = departmentsService;
			_userProfileService = userProfileService;
			_memberSensitiveDataService = memberSensitiveDataService;
			_userStateService = userStateService;
			_departmentGroupsService = departmentGroupsService;
			_personnelRolesService = personnelRolesService;
			_departmentSettingsService = departmentSettingsService;
			_authorizationService = authorizationService;
			_customStateService = customStateService;
			_userDefinedFieldsService = userDefinedFieldsService;
		}
		#endregion Members and Constructors

		/// <summary>
		/// Gets information about a specific person
		/// </summary>
		/// <param name="userId">UserId of the person to get info for</param>
		/// <returns>PersonnelInfoResult with information pertaining to that user</returns>
		[HttpGet("GetPersonnelInfo")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Personnel_View)]
		public async Task<ActionResult<PersonnelInfoResult>> GetPersonnelInfo(string userId)
		{
			var result = new PersonnelInfoResult();
			var user = _usersService.GetUserById(userId);

			if (user == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);

				return result;
			}

			// The membership in this department decides, not the department the person has active: someone in two departments is
			// listed in both.
			var member = await _departmentsService.GetDepartmentMemberAsync(user.UserId, DepartmentId);
			if (member == null || member.IsDeleted)
				return Unauthorized();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			if (department == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);

				return result;
			}

			if (!await _authorizationService.CanUserViewPersonViaMatrixAsync(user.UserId, UserId, DepartmentId))
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);

				return result;
			}

			// A hidden or disabled person only for department admins, the admins of their group, and themselves (GitHub #311).
			var group = await _departmentGroupsService.GetGroupForUserAsync(user.UserId, DepartmentId);
			if (!PersonnelListVisibilityHelper.CanViewMemberProfile(member, department, group, UserId))
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);

				return result;
			}

			var profile = await _userProfileService.GetProfileByUserIdAsync(user.UserId);
			await ApplyMemberIdentificationNumberAsync(profile);
			var roles = await _personnelRolesService.GetRolesForUserAsync(user.UserId, DepartmentId);
			var action = await _actionLogsService.GetLastActionLogForUserAsync(user.UserId, DepartmentId);
			var userState = await _userStateService.GetLastUserStateByUserIdAsync(user.UserId);
			var canViewPII = await _authorizationService.CanUserViewPIIAsync(UserId, DepartmentId);
			var canViewLocation = await _authorizationService.CanUserViewPersonLocationViaMatrixAsync(user.UserId, UserId, DepartmentId);

			var defaultStatus = await _customStateService.GetDefaultPersonnelStatusAsync(DepartmentId);
			result.Data = await ConvertPersonnelInfo(user, department, profile, group, roles, action, userState, canViewPII, canViewLocation, defaultStatus);
			result.Data.IsExternal = IsExternalMember(group, await _departmentGroupsService.GetExternalGroupIdsAsync(DepartmentId));

			await FillDestinationNamesAsync(new[] { result.Data });

			var udfValues = await _userDefinedFieldsService.GetFieldValuesForEntityAsync(DepartmentId, (int)UdfEntityType.Personnel, user.UserId);
			// Only the values the caller may see: the Udf view right (ViewUdfFields) and each field's visibility, the
			// rule the MVC person page and the UserDefinedFields endpoints apply.
			if (udfValues != null && udfValues.Any())
				udfValues = await _userDefinedFieldsService.FilterValuesVisibleToUserAsync(DepartmentId, (int)UdfEntityType.Personnel, udfValues,
					HttpContext.User.HasClaim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.View),
					department != null && department.IsUserAnAdmin(UserId),
					await _departmentGroupsService.IsUserAGroupAdminAsync(UserId, DepartmentId));
			if (udfValues != null && udfValues.Any())
			{
				result.Data.UdfValues = udfValues.Select(v => new UdfFieldValueResultData
				{
					UdfFieldValueId = v.UdfFieldValueId,
					UdfFieldId = v.UdfFieldId,
					UdfDefinitionId = v.UdfDefinitionId,
					EntityId = v.EntityId,
					EntityType = v.EntityType,
					Value = v.Value
				}).ToList();
			}

			return Ok(result);
		}

		/// <summary>
		/// Gets information about all users in a department
		/// </summary>
		/// <param name="activeFilter">The active filter to reduce personnel returned</param>
		/// <returns>PersonnelInfoResult with information pertaining to that user</returns>
		[HttpGet("GetAllPersonnelInfos")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Personnel_View)]
		public async Task<ActionResult<GetAllPersonnelInfosResult>> GetAllPersonnelInfos(string activeFilter)
		{
			var result = new GetAllPersonnelInfosResult();
			result.Data = new List<PersonnelInfoResultData>();

			string[] activeFilters = null;
			if (!String.IsNullOrWhiteSpace(activeFilter))
			{
				var filter = HttpUtility.UrlDecode(activeFilter);
				activeFilters = filter.Split(char.Parse("|"));
			}

			var filters = await GetFilterOptions();
			var actionLogs = await _actionLogsService.GetLastActionLogsForDepartmentAsync(DepartmentId, includeHiddenAndDisabled: true);
			var userStates = await _userStateService.GetLatestStatesForDepartmentAsync(DepartmentId);
			var defaultStatus = await _customStateService.GetDefaultPersonnelStatusAsync(DepartmentId);
			var users = await _departmentsService.GetAllUsersForDepartmentAsync(DepartmentId);
			Department department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var personnelNames = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);

			var personnelSortOrder = await _departmentSettingsService.GetDepartmentPersonnelSortOrderAsync(DepartmentId);
			var personnelStatusSortOrder = await _departmentSettingsService.GetDepartmentPersonnelListStatusSortOrderAsync(DepartmentId);
			var canViewPII = await _authorizationService.CanUserViewPIIAsync(UserId, DepartmentId);
			var departmentMembers = await _departmentsService.GetAllMembersForDepartmentAsync(DepartmentId);

			// Department-scoped identification numbers, resolved ONCE for the whole roster (plan 5.1).
			// Doing this per member would read every DepartmentMemberSensitiveData row in the
			// department and run a protected resolution on each pass of the loop.
			var sensitiveByUser = await _memberSensitiveDataService.GetResolvedForDepartmentAsync(DepartmentId,
				Request.Headers[DataProtectionController.GrantHeader].ToString(), UserId);

			// One read each for the whole roster too, instead of one per person.
			var groupsByUser = new Dictionary<string, DepartmentGroup>(await _departmentGroupsService.GetAllDepartmentGroupsForDepartmentAsync(DepartmentId) ?? new Dictionary<string, DepartmentGroup>(), StringComparer.OrdinalIgnoreCase);
			var rolesByUser = new Dictionary<string, List<PersonnelRole>>(await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(DepartmentId) ?? new Dictionary<string, List<PersonnelRole>>(), StringComparer.OrdinalIgnoreCase);
			var profilesByUser = new Dictionary<string, UserProfile>(await _userProfileService.GetAllProfilesForDepartmentAsync(DepartmentId) ?? new Dictionary<string, UserProfile>(), StringComparer.OrdinalIgnoreCase);

			var externalGroupIds = await _departmentGroupsService.GetExternalGroupIdsAsync(DepartmentId);

			foreach (var u in users)
			{
				if (!await _authorizationService.CanUserViewPersonViaMatrixAsync(u.UserId, UserId, DepartmentId))
					continue;

				// Hidden and disabled people: department admins, and the admins of their group, only (GitHub #311). The
				// within-limits user list already leaves them out (the apps also pick dispatch targets from this list), so this
				// holds the web personnel list's rule should that list ever widen.
				var member = departmentMembers.FirstOrDefault(x => x.UserId == u.UserId);
				groupsByUser.TryGetValue(u.UserId, out var group);
				if (!PersonnelListVisibilityHelper.CanViewMember(member, department, group, UserId))
					continue;

				var log = (from l in actionLogs
						   where l.UserId == u.UserId
						   select l).FirstOrDefault();

				var state = (from l in userStates
							 where l.UserId == u.UserId
							 select l).FirstOrDefault();

				var name = await UserHelper.GetFullNameForUser(personnelNames, u.UserName, u.UserId);
				var roles = rolesByUser.TryGetValue(u.UserId, out var userRoles) && userRoles != null ? userRoles.Where(x => x != null).ToList() : new List<PersonnelRole>();
				if (!profilesByUser.TryGetValue(u.UserId, out var profile) || profile == null)
					profile = await _userProfileService.GetProfileByUserIdAsync(u.UserId);

				// Stamped from the map fetched once above. Calling the single-profile helper here
				// would reload and re-resolve every DepartmentMemberSensitiveData row in the
				// department on each iteration — one full-table read and one protected resolution
				// per member.
				if (profile != null)
					profile.IdentificationNumber = profile.UserId != null &&
						sensitiveByUser.TryGetValue(profile.UserId, out var sensitive)
						? sensitive.IdentificationNumber
						: null;

				var canViewLocation = await _authorizationService.CanUserViewPersonLocationViaMatrixAsync(u.UserId, UserId, DepartmentId);
				var s = await ConvertPersonnelInfo(u, department, profile, group, roles, log, state, canViewPII, canViewLocation, defaultStatus);
				s.IsExternal = IsExternalMember(group, externalGroupIds);

				if (log != null)
				{
					if (personnelStatusSortOrder != null && personnelStatusSortOrder.Any())
					{
						var statusSorting = personnelStatusSortOrder.FirstOrDefault(x => x.StatusId == log.ActionTypeId);
						if (statusSorting != null)
							s.Weight = statusSorting.Weight;
						else
							s.Weight = 9000;
					}
					else
					{
						s.Weight = 9000;
					}
				}
				else
					s.Weight = 9000;

				if (activeFilter != null && activeFilter.Any())
				{
					foreach (var afilter in activeFilters)
					{
						if (String.IsNullOrWhiteSpace(afilter) || afilter.Length <= 2)
							continue;

						var text = GetTextValue(afilter, filters);

						if (afilter.Substring(0, 2) == "G:")
						{
							if (group != null && group.Name != null && text == group.Name)
							{
								result.Data.Add(s);
								break;
							}
						}
						else if (afilter.Substring(0, 2) == "R:")
						{
							if (roles.Any(x => x.Name == text))
							{
								result.Data.Add(s);
								break;
							}
						}
						else if (afilter.Substring(0, 2) == "U:")
						{
							if (state != null && !String.IsNullOrWhiteSpace(text))
							{
								if (s.Staffing.ToString() == text || s.Staffing.ToString() == text.Replace(" ", ""))
								{
									result.Data.Add(s);
									break;
								}
							}
						}
						else if (afilter.Substring(0, 2) == "S:")
						{
							if (state != null && !String.IsNullOrWhiteSpace(text))
							{
								if (s.Status.ToString() == text || s.Status.ToString() == text.Replace(" ", ""))
								{
									result.Data.Add(s);
									break;
								}
							}
						}

					}
				}
				else
				{
					result.Data.Add(s);
				}
			}

			await FillDestinationNamesAsync(result.Data);

			switch (personnelSortOrder)
			{
				case PersonnelSortOrders.Default:
					result.Data = result.Data.OrderBy(x => x.Weight).ToList();
					break;
				case PersonnelSortOrders.FirstName:
					result.Data = result.Data.OrderBy(x => x.Weight).ThenBy(x => x.FirstName).ToList();
					break;
				case PersonnelSortOrders.LastName:
					result.Data = result.Data.OrderBy(x => x.Weight).ThenBy(x => x.LastName).ToList();
					break;
				case PersonnelSortOrders.Group:
					result.Data = result.Data.OrderBy(x => x.Weight).ThenBy(x => x.GroupId).ToList();
					break;
				default:
					result.Data = result.Data.OrderBy(x => x.Weight).ToList();
					break;
			}

			result.PageSize = result.Data.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Gets all the options available to filter personnel against compatible Resgrid APIs
		/// </summary>
		/// <returns>GetPersonnelFilterOptionsResult with information pertaining to each filter option</returns>
		[HttpGet("GetPersonnelFilterOptions")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Personnel_View)]
		public async Task<ActionResult<GetPersonnelFilterOptionsResult>> GetPersonnelFilterOptions()
		{
			var result = new GetPersonnelFilterOptionsResult();
			result.Data = new List<FilterResult>();

			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			var roles = await _personnelRolesService.GetAllRolesForDepartmentAsync(DepartmentId);

			var customState = await _customStateService.GetActivePersonnelStateForDepartmentAsync(DepartmentId);
			List<CustomStateDetail> statuses = new List<CustomStateDetail>();

			if (customState == null || customState.GetActiveDetails() == null || customState.GetActiveDetails().Count() <= 0)
				statuses = _customStateService.GetDefaultPersonStatuses();
			else
				statuses = customState.GetActiveDetails();

			var customStateStaffing = await _customStateService.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId);
			List<CustomStateDetail> staffing = new List<CustomStateDetail>();

			if (customStateStaffing == null || customStateStaffing.GetActiveDetails() == null || customStateStaffing.GetActiveDetails().Count() <= 0)
				staffing = _customStateService.GetDefaultPersonStaffings();
			else
				staffing = customStateStaffing.GetActiveDetails();

			var everyone = new FilterResult()
			{
				Id = "0",
				Type = "",
				Name = "Everyone"
			};
			result.Data.Add(everyone);

			if (groups != null && groups.Any())
			{
				foreach (var group in groups)
				{
					result.Data.Add(new FilterResult()
					{
						Id = $"G:{group.DepartmentGroupId}",
						Type = "Groups",
						Name = group.Name
					});
				}
			}

			if (roles != null && roles.Any())
			{
				foreach (var role in roles)
				{
					result.Data.Add(new FilterResult()
					{
						Id = $"R:{role.PersonnelRoleId}",
						Type = "Roles",
						Name = role.Name
					});
				}
			}

			if (staffing != null && staffing.Any())
			{
				foreach (var staff in staffing)
				{
					result.Data.Add(new FilterResult()
					{
						Id = $"U:{staff.CustomStateDetailId}",
						Type = "Staffing",
						Name = staff.ButtonText
					});
				}
			}

			if (statuses != null && statuses.Any())
			{
				foreach (var stat in statuses)
				{
					result.Data.Add(new FilterResult()
					{
						Id = $"S:{stat.CustomStateDetailId}",
						Type = "Status",
						Name = stat.ButtonText
					});
				}
			}

			result.PageSize = result.Data.Count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Whether the person's group is external (externalGroupIds from IDepartmentGroupsService.GetExternalGroupIdsAsync). A
		/// person in no group never is.
		/// </summary>
		public static bool IsExternalMember(DepartmentGroup group, ICollection<int> externalGroupIds)
		{
			return group != null && externalGroupIds != null && externalGroupIds.Contains(group.DepartmentGroupId);
		}

		/// <summary>
		/// The person's info for a caller. Without Security &gt; See Personnel Locations for this person (canViewLocation,
		/// from CanUserViewPersonLocationViaMatrixAsync) the last status position is left out. defaultStatus (from
		/// ICustomStateService.GetDefaultPersonnelStatusAsync) is shown when there is no status inside the auto-available hour.
		/// </summary>
		public static async Task<PersonnelInfoResultData> ConvertPersonnelInfo(IdentityUser user, Department department, UserProfile profile,
			DepartmentGroup group, List<PersonnelRole> roles, ActionLog action, UserState userState, bool canViewPII, bool canViewLocation,
			CustomStateDetail defaultStatus = null)
		{
			var personnelData = new PersonnelInfoResultData();
			if (profile != null)
			{
				personnelData.FirstName = profile.FirstName;
				personnelData.LastName = profile.LastName;
				personnelData.IdentificationNumber = profile.IdentificationNumber;

				if (canViewPII)
					personnelData.MobilePhone = profile.MobileNumber;
			}
			else
			{
				personnelData.FirstName = "Unknown";
				personnelData.LastName = "Check Profile";
				personnelData.IdentificationNumber = "";
				personnelData.MobilePhone = "";
			}

			personnelData.DepartmentId = department.DepartmentId.ToString();
			personnelData.UserId = user.UserId.ToString();

			if (canViewPII)
				personnelData.EmailAddress = user.Email;

			if (group != null)
			{
				personnelData.GroupId = group.DepartmentGroupId.ToString();
				personnelData.GroupName = group.Name;
			}

			personnelData.Roles = new List<string>();
			if (roles != null && roles.Count > 0)
			{
				foreach (var role in roles)
				{
					personnelData.Roles.Add(role.Name);
				}
			}

			personnelData.RoleIconUrl = TypeIcons.ApiIconUrl(Config.SystemBehaviorConfig.ResgridApiBaseUrl, TypeIcons.MapIconRole(roles));

			personnelData.StatusId = ((int)ActionTypes.StandingBy).ToString();

			if (userState == null)
			{
				personnelData.Staffing = "Available";
				personnelData.StaffingColor = "#000";
				personnelData.StaffingBaseType = (int)StaffingBaseTypes.Available;
				personnelData.StaffingTimestampUtc = DateTime.UtcNow;
				personnelData.StaffingTimestamp = personnelData.StaffingTimestampUtc.TimeConverter(department);
			}
			else
			{
				var staffing = await CustomStatesHelper.GetCustomPersonnelStaffing(department.DepartmentId, userState);

				personnelData.StaffingId = userState.State.ToString();
				personnelData.StaffingTimestampUtc = userState.Timestamp;
				personnelData.StaffingTimestamp = userState.Timestamp.TimeConverter(department);

				if (staffing != null)
				{
					personnelData.Staffing = staffing.ButtonText;
					personnelData.StaffingColor = staffing.ButtonClassToColor();
					personnelData.StaffingBaseType = staffing.BaseType;
				}
				else
				{
					personnelData.Staffing = "Available";
					personnelData.StaffingColor = "#000";
					personnelData.StaffingBaseType = (int)StaffingBaseTypes.None;
				}
			}

			if (action == null)
			{
				// No status, or none inside the auto-available hour: defaultStatus is the department's own Available option
				// when it uses custom staff statuses (the built-in Standing By is not one of them); without it, Standing By.
				var available = defaultStatus;

				personnelData.StatusTimestampUtc = DateTime.UtcNow;
				personnelData.StatusTimestamp = personnelData.StatusTimestampUtc.TimeConverter(department);
				personnelData.StatusId = (available?.CustomStateDetailId ?? (int)ActionTypes.StandingBy).ToString();
				personnelData.Status = available?.ButtonText ?? "Standing By";
				personnelData.StatusColor = available?.ButtonClassToColor() ?? "#777";
				personnelData.StatusBaseType = (int)ActionBaseTypes.Available;
			}
			else
			{
				var status = await CustomStatesHelper.GetCustomPersonnelStatus(department.DepartmentId, action);

				if (status != null)
				{
					personnelData.Status = status.ButtonText;
					personnelData.StatusColor = status.ButtonClassToColor();
					personnelData.StatusBaseType = status.BaseType;
				}
				else
				{
					personnelData.Status = "Standing By";
					personnelData.StatusColor = "#000";
					personnelData.StatusBaseType = (int)ActionBaseTypes.None;
				}

				personnelData.StatusId = action.ActionTypeId.ToString();
				personnelData.StatusTimestampUtc = action.Timestamp;
				personnelData.StatusTimestamp = action.Timestamp.TimeConverter(department);

				if (canViewLocation)
					personnelData.Location = action.GeoLocationData;

				// A typed destination belongs to any status, the department's own included; untyped legacy rows only
				// carried one for the built-in responding / available-at-station statuses.
				if (action.DestinationId.HasValue)
				{
					personnelData.StatusDestinationType = action.DestinationType;

					if (action.DestinationType.HasValue)
						personnelData.StatusDestinationId = action.DestinationId.Value.ToString();
					else if (action.ActionTypeId == (int)ActionTypes.RespondingToScene)
						personnelData.StatusDestinationId = action.DestinationId.Value.ToString();
					else if (action.ActionTypeId == (int)ActionTypes.RespondingToStation)
						personnelData.StatusDestinationId = action.DestinationId.Value.ToString();
					else if (action.ActionTypeId == (int)ActionTypes.AvailableStation)
						personnelData.StatusDestinationId = action.DestinationId.Value.ToString();
				}
			}

			return personnelData;
		}

		private Task FillDestinationNamesAsync(IEnumerable<PersonnelInfoResultData> people) =>
			_destinationNames.FillAsync(DepartmentId, UserId, people, p => (p.StatusDestinationId, DestinationTypeOf(p)), (p, name) => p.StatusDestinationName = name);

		/// <summary>The status's destination type; an untyped legacy row's follows from its built-in status.</summary>
		private static int? DestinationTypeOf(PersonnelInfoResultData person) =>
			int.TryParse(person.StatusId, out var actionTypeId)
				? (int)new ActionLog { ActionTypeId = actionTypeId, DestinationType = person.StatusDestinationType }.GetEffectiveDestinationType()
				: person.StatusDestinationType;

		private async Task<List<FilterResult>> GetFilterOptions()
		{
			var result = new List<FilterResult>();

			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			var roles = await _personnelRolesService.GetAllRolesForDepartmentAsync(DepartmentId);

			var customState = await _customStateService.GetActivePersonnelStateForDepartmentAsync(DepartmentId);
			List<CustomStateDetail> statuses = new List<CustomStateDetail>();

			if (customState == null || customState.GetActiveDetails() == null || customState.GetActiveDetails().Count() <= 0)
				statuses = _customStateService.GetDefaultPersonStatuses();
			else
				statuses = customState.GetActiveDetails();

			var customStateStaffing = await _customStateService.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId);
			List<CustomStateDetail> staffing = new List<CustomStateDetail>();

			if (customStateStaffing == null || customStateStaffing.GetActiveDetails() == null || customStateStaffing.GetActiveDetails().Count() <= 0)
				staffing = _customStateService.GetDefaultPersonStaffings();
			else
				staffing = customStateStaffing.GetActiveDetails();

			var everyone = new FilterResult()
			{
				Id = "0",
				Type = "",
				Name = "Everyone"
			};
			result.Add(everyone);

			if (groups != null && groups.Any())
			{
				foreach (var group in groups)
				{
					result.Add(new FilterResult()
					{
						Id = $"G:{group.DepartmentGroupId}",
						Type = "Groups",
						Name = group.Name
					});
				}
			}

			if (roles != null && roles.Any())
			{
				foreach (var role in roles)
				{
					result.Add(new FilterResult()
					{
						Id = $"R:{role.PersonnelRoleId}",
						Type = "Roles",
						Name = role.Name
					});
				}
			}

			if (staffing != null && staffing.Any())
			{
				foreach (var staff in staffing)
				{
					result.Add(new FilterResult()
					{
						Id = $"U:{staff.CustomStateDetailId}",
						Type = "Staffing",
						Name = staff.ButtonText
					});
				}
			}

			if (statuses != null && statuses.Any())
			{
				foreach (var stat in statuses)
				{
					result.Add(new FilterResult()
					{
						Id = $"S:{stat.CustomStateDetailId}",
						Type = "Status",
						Name = stat.ButtonText
					});
				}
			}

			/*var status1 = new FilterResult();
			status1.Id = string.Format("U:{0}", (int)UserStateTypes.Available);
			status1.Type = "Staffing";
			status1.Name = UserStateTypes.Available.GetDisplayString();
			result.Add(status1);

			var status2 = new FilterResult();
			status2.Id = string.Format("U:{0}", (int)UserStateTypes.Delayed);
			status2.Type = "Staffing";
			status2.Name = UserStateTypes.Delayed.GetDisplayString();
			result.Add(status2);

			var status3 = new FilterResult();
			status3.Id = string.Format("U:{0}", (int)UserStateTypes.Committed);
			status3.Type = "Staffing";
			status3.Name = UserStateTypes.Committed.GetDisplayString();
			result.Add(status3);

			var status4 = new FilterResult();
			status4.Id = string.Format("U:{0}", (int)UserStateTypes.OnShift);
			status4.Type = "Staffing";
			status4.Name = UserStateTypes.OnShift.GetDisplayString();
			result.Add(status4);

			var status5 = new FilterResult();
			status5.Id = string.Format("U:{0}", (int)UserStateTypes.Unavailable);
			status5.Type = "Staffing";
			status5.Name = UserStateTypes.Unavailable.GetDisplayString();
			result.Add(status5);*/

			return result;
		}

		private string GetTextValue(string filter, List<FilterResult> filters)
		{
			return filters.Where(x => x.Id == filter).Select(y => y.Name).FirstOrDefault();
		}

		/// <summary>
		/// Replaces the profile's legacy global identification number with the DEPARTMENT-SCOPED one
		/// (ADP plan 5.1): a badge number is department-issued, so the value a caller sees must be
		/// the one THIS department holds. Resolved through the protected pipeline — plaintext with a
		/// valid grant, the REDACTED placeholder without one.
		/// </summary>
		private async Task ApplyMemberIdentificationNumberAsync(UserProfile profile)
		{
			if (profile == null)
				return;

			await _memberSensitiveDataService.ApplyIdentificationNumbersAsync(DepartmentId, new[] { profile },
				Request.Headers[DataProtectionController.GrantHeader].ToString(), UserId);
		}

	}
}

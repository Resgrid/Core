using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model.Services;
using System.Threading.Tasks;
using System.Collections.Generic;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Security;
using Resgrid.Model;
using Resgrid.Model.Providers;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Call Priorities, for example Low, Medium, High. Call Priorities can be system provided ones or custom for a department
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class SecurityController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IPermissionsService _permissionsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IUserProfileService _userProfileService;
		private readonly INovuProvider _novuProvider;
		private readonly IDepartmentTasksService _departmentTasksService;
		private readonly ITimeOffService _timeOffService;
		private readonly IShiftTradeLedgerService _shiftTradeLedgerService;
		private readonly IRecallService _recallService;
		private readonly IVacancyService _vacancyService;
		private readonly IRosterShareService _rosterShareService;
		private readonly ICallbackListService _callbackListService;

		/// <summary>
		/// Operations to perform against the security sub-system
		/// </summary>
		public SecurityController(IDepartmentsService departmentsService, IDepartmentGroupsService departmentGroupsService,
			IPermissionsService permissionsService, IPersonnelRolesService personnelRolesService, IUserProfileService userProfileService,
			INovuProvider novuProvider, IDepartmentTasksService departmentTasksService, ITimeOffService timeOffService,
			IShiftTradeLedgerService shiftTradeLedgerService, IRecallService recallService, IVacancyService vacancyService,
			IRosterShareService rosterShareService = null, ICallbackListService callbackListService = null)
		{
			_departmentsService = departmentsService;
			_departmentGroupsService = departmentGroupsService;
			_permissionsService = permissionsService;
			_personnelRolesService = personnelRolesService;
			_userProfileService = userProfileService;
			_novuProvider = novuProvider;
			_departmentTasksService = departmentTasksService;
			_timeOffService = timeOffService;
			_shiftTradeLedgerService = shiftTradeLedgerService;
			_recallService = recallService;
			_vacancyService = vacancyService;
			_rosterShareService = rosterShareService;
			_callbackListService = callbackListService;
		}
		#endregion Members and Constructors

		/// <summary>
		/// Gets the current users department rights
		/// </summary>
		/// <returns>DepartmentRightsResult object with the department rights and group memberships</returns>
		[HttpGet("GetCurrentUsersRights")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		public async Task<ActionResult<DepartmentRightsResult>> GetCurrentUsersRights()
		{
			var result = new DepartmentRightsResult();
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var departmentMembership = await _departmentsService.GetDepartmentMemberAsync(UserId, DepartmentId, false);
			var roles = await _personnelRolesService.GetRolesForUserAsync(UserId, DepartmentId);

			if (departmentMembership == null || department == null)
				return Unauthorized();

			if (departmentMembership.IsAdmin.HasValue)
				result.Data.IsAdmin = departmentMembership.IsAdmin.Value;

			if (department.ManagingUserId == UserId)
				result.Data.IsAdmin = true;

			result.Data.DepartmentId = department.DepartmentId.ToString();
			result.Data.DepartmentName = department.Name;
			result.Data.DepartmentCode = department.Code;

			// Only ever this user's own subscribers: the hash is what lets a client open that inbox once Novu
			// enforces HMAC. Unit inboxes are fetched per unit (Inbox/GetUnitSubscriberHash).
			result.Data.NovuSubscriberHash = _novuProvider.GetUserSubscriberHash(UserId, department.Code);
			result.Data.NovuICSubscriberHash = _novuProvider.GetICUserSubscriberHash(UserId, department.Code);
			result.Data.NovuDispatchSubscriberHash = _novuProvider.GetDispatchUserSubscriberHash(UserId, department.Code);

			var profile = await _userProfileService.GetProfileByUserIdAsync(UserId);
			result.Data.EmailAddress = profile?.MembershipEmail;
			result.Data.FullName = profile?.FullName.AsFirstNameLastName;

			bool isGroupAdmin = false;
			result.Data.Groups = new List<GroupRightData>();

			var group = await _departmentGroupsService.GetGroupForUserAsync(UserId, DepartmentId);

			if (group != null)
			{
				var groupRight = new GroupRightData();
				groupRight.GroupId = group.DepartmentGroupId.ToString();
				groupRight.IsGroupAdmin = group.IsUserGroupAdmin(UserId);

				if (groupRight.IsGroupAdmin)
					isGroupAdmin = true;

				result.Data.Groups.Add(groupRight);
			}

			var createCallPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.CreateCall);
			var viewPIIPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.ViewPersonalInfo);
			var createNotePermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.CreateNote);
			var createMessagePermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.CreateMessage);
			var createWorkflowPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.CreateWorkflow);
			var manageWorkflowCredentialPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.ManageWorkflowCredentials);
			var viewWorkflowRunsPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.ViewWorkflowRuns);
			var dispatchAppLoginPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.DispatchAppLogin);
			var commandAppLoginPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.CommandAppLogin);
			// No View Command Boards row follows the Command App Login row (ICommandAccessService.CanViewCommandBoardsAsync).
			var viewCommandBoardsPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.ViewCommandBoards) ?? commandAppLoginPermission;
			var closeCallPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.CloseCall);
			var deleteCallPermission = await _permissionsService.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.DeleteCall);

			result.Data.CanViewPII = _permissionsService.IsUserAllowed(viewPIIPermission, result.Data.IsAdmin, isGroupAdmin, roles);
			result.Data.CanCreateCalls = _permissionsService.IsUserAllowed(createCallPermission, result.Data.IsAdmin, isGroupAdmin, roles);
			// CloseCall and DeleteCall also need the Call_Update / Call_Delete claims, which the Create Call permission grants
			// (ClaimsLogic.AddCallClaims), so both rights include it.
			result.Data.CanCloseCalls = result.Data.CanCreateCalls && _permissionsService.IsUserAllowed(closeCallPermission, result.Data.IsAdmin, isGroupAdmin, roles);
			result.Data.CanDeleteCalls = result.Data.CanCreateCalls && _permissionsService.IsUserAllowed(deleteCallPermission, result.Data.IsAdmin, isGroupAdmin, roles);
			result.Data.CanAddNote = _permissionsService.IsUserAllowed(createNotePermission, result.Data.IsAdmin, isGroupAdmin, roles);
			result.Data.CanCreateMessage = _permissionsService.IsUserAllowed(createMessagePermission, result.Data.IsAdmin, isGroupAdmin, roles);
			result.Data.CanCreateWorkflow = _permissionsService.IsUserAllowed(createWorkflowPermission, result.Data.IsAdmin, isGroupAdmin, roles);
			result.Data.CanManageWorkflowCredentials = _permissionsService.IsUserAllowed(manageWorkflowCredentialPermission, result.Data.IsAdmin, isGroupAdmin, roles);
			result.Data.CanViewWorkflowRuns = _permissionsService.IsUserAllowed(viewWorkflowRunsPermission, result.Data.IsAdmin, isGroupAdmin, roles);
			result.Data.CanLoginToDispatchApp = _permissionsService.IsUserAllowed(dispatchAppLoginPermission, result.Data.IsAdmin, isGroupAdmin, roles);
			result.Data.CanLoginToCommandApp = _permissionsService.IsUserAllowed(commandAppLoginPermission, result.Data.IsAdmin, isGroupAdmin, roles);
			result.Data.CanViewCommandBoards = _permissionsService.IsUserAllowed(viewCommandBoardsPermission, result.Data.IsAdmin, isGroupAdmin, roles);

			await SetWorkforceProRightsAsync(result.Data);
			await SetTimeOffRightsAsync(result.Data);
			await SetTradeLedgerRightsAsync(result.Data);
			await SetRecallRightsAsync(result.Data);
			await SetVacancyRightsAsync(result.Data);
			await SetShiftSharingRightsAsync(result.Data);
			await SetHiringAssistantRightsAsync(result.Data);

			result.PageSize = 1;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);

			return result;
		}

		/// <summary>
		/// Workforce Pro navigation rights (shifts plan §12.4 rule 7) from the Tasks module access. Fails closed: any error reads as not
		/// offered, no seat, cannot manage, and never fails the rights call the apps sign in with.
		/// </summary>
		private async Task SetWorkforceProRightsAsync(DepartmentRightsResultData data)
		{
			try
			{
				var access = await _departmentTasksService.GetAccessAsync(new Resgrid.Model.DepartmentTasks.DepartmentTaskActor { DepartmentId = DepartmentId, UserId = UserId });
				data.TasksOffered = access?.Offered == true;
				data.HoldsWorkforceProSeat = data.TasksOffered && access.HoldsSeat;
				data.CanManageTasks = data.TasksOffered && access.CanManage;
			}
			catch (System.Exception ex)
			{
				if (!(ex is Resgrid.Model.DepartmentTasks.DepartmentTaskException))
					Resgrid.Framework.Logging.LogException(ex, "Security/GetCurrentUsersRights: the Workforce Pro task access could not be read; failing closed.");
				data.TasksOffered = false;
				data.HoldsWorkforceProSeat = false;
				data.CanManageTasks = false;
			}
		}

		/// <summary>
		/// Shifts time off navigation right (SM4): the user may decide time off (Approve Time Off, a department admin, or an approver under
		/// a policy) and the department's time-off flag is on. Fails closed and never fails the rights call.
		/// </summary>
		private async Task SetTimeOffRightsAsync(DepartmentRightsResultData data)
		{
			try
			{
				data.CanApproveTimeOff = await _timeOffService.CanApproveAnyAsync(DepartmentId, UserId);
			}
			catch (System.Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Security/GetCurrentUsersRights: the time-off approver right could not be read; failing closed.");
				data.CanApproveTimeOff = false;
			}
		}

		/// <summary>
		/// Shifts trade ledger navigation right (SM4): the user holds Manage Trade Ledger (146) or is a department admin, and the department's
		/// Shifts.TradeLedger flag is on. Every member has their own ledger without it. Fails closed and never fails the rights call.
		/// </summary>
		private async Task SetTradeLedgerRightsAsync(DepartmentRightsResultData data)
		{
			try
			{
				var access = await _shiftTradeLedgerService.GetAccessAsync(DepartmentId, UserId);
				data.CanManageTradeLedger = access != null && access.Enabled && access.CanManage;
			}
			catch (System.Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Security/GetCurrentUsersRights: the trade ledger right could not be read; failing closed.");
				data.CanManageTradeLedger = false;
			}
		}

		/// <summary>
		/// Shifts recall navigation right (SM5): the user holds Start Recall (151) or is a department admin, and the department's Shifts.Recall
		/// flag and Shifts module are on. Every active member answers their own recalls without it. Fails closed and never fails the rights call.
		/// </summary>
		private async Task SetRecallRightsAsync(DepartmentRightsResultData data)
		{
			try
			{
				var access = await _recallService.GetAccessAsync(DepartmentId, UserId);
				data.CanStartRecall = access != null && access.Enabled && access.CanStart;
			}
			catch (System.Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Security/GetCurrentUsersRights: the recall right could not be read; failing closed.");
				data.CanStartRecall = false;
			}
		}

		/// <summary>
		/// Shifts vacancies and callbacks navigation right (SM5): the user manages vacancies for the department or for at least one group (Manage
		/// Shifts or a department admin), and the department's Shifts.Vacancies flag and Shifts module are on. Every member answers their own
		/// offers without it. Fails closed and never fails the rights call.
		/// </summary>
		private async Task SetVacancyRightsAsync(DepartmentRightsResultData data)
		{
			try
			{
				var access = await _vacancyService.GetAccessAsync(DepartmentId, UserId);
				data.CanManageVacancies = access != null && access.Enabled && access.CanManageAny;
			}
			catch (System.Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Security/GetCurrentUsersRights: the vacancy right could not be read; failing closed.");
				data.CanManageVacancies = false;
			}
		}

		/// <summary>
		/// Shifts sharing navigation right (SM2): the user may share rosters (Share Shift Rosters 152 or a department admin; a group-locked
		/// holder over at least one own group) and the Shifts module is on. Fails closed and never fails the rights call.
		/// </summary>
		private async Task SetShiftSharingRightsAsync(DepartmentRightsResultData data)
		{
			try
			{
				var access = _rosterShareService == null ? null : await _rosterShareService.GetAccessAsync(DepartmentId, UserId);
				data.CanShareShiftRosters = access != null && access.Enabled && access.CanShareAny;
			}
			catch (System.Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Security/GetCurrentUsersRights: the roster sharing right could not be read; failing closed.");
				data.CanShareShiftRosters = false;
			}
		}

		/// <summary>
		/// Workforce Pro SM6 Hiring Assistant rights: whether it is offered (Workforce.Pro and Workforce.HiringAssistant on) and licensed (the
		/// add-on in force), whether the user may read the ranking lists (Manage Callback Lists 156 or a department admin; read-only after a
		/// lapse) and manage them (also licensed and seated; forced hire needs this plus Manage Vacancies on the vacancy). Every member sees
		/// their own list place without them. Fails closed and never fails the rights call.
		/// </summary>
		private async Task SetHiringAssistantRightsAsync(DepartmentRightsResultData data)
		{
			try
			{
				var access = _callbackListService == null ? null : await _callbackListService.GetAccessAsync(DepartmentId, UserId);
				data.HiringAssistantOffered = access?.Offered == true;
				data.HiringAssistantLicensed = data.HiringAssistantOffered && access.Licensed;
				data.CanViewCallbackLists = data.HiringAssistantOffered && access.CanView;
				data.CanManageCallbackLists = data.HiringAssistantOffered && access.CanManage;
			}
			catch (System.Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Security/GetCurrentUsersRights: the Hiring Assistant rights could not be read; failing closed.");
				data.HiringAssistantOffered = false;
				data.HiringAssistantLicensed = false;
				data.CanViewCallbackLists = false;
				data.CanManageCallbackLists = false;
			}
		}
	}
}

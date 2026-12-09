using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.Security
{
	public class DepartmentRightsResult : StandardApiResponseV4Base
	{
		/// <summary>
		/// Response Data
		/// </summary>
		public DepartmentRightsResultData Data { get; set; }

		/// <summary>
		/// Default constructor
		/// </summary>
		public DepartmentRightsResult()
		{
			Data = new DepartmentRightsResultData();
		}
	}

	/// <summary>
	/// Object that denotes the right assignments for a user in a department
	/// </summary>
	public class DepartmentRightsResultData
	{
		/// <summary>
		/// Department name
		/// </summary>
		public string DepartmentName { get; set; }

		/// <summary>
		/// Department code
		/// </summary>
		public string DepartmentCode { get; set; }

		/// <summary>
		/// Novu subscriberHash for the user's Responder app inbox subscriber ({DepartmentCode}_User_{userId}). Pass it
		/// with the subscriber id when opening the inbox; required once the Novu environment enforces HMAC. Null when
		/// Novu is not configured.
		/// </summary>
		public string NovuSubscriberHash { get; set; }

		/// <summary>
		/// Novu subscriberHash for the user's IC app inbox subscriber ({DepartmentCode}_IC_User_{userId}).
		/// Null when Novu is not configured.
		/// </summary>
		public string NovuICSubscriberHash { get; set; }

		/// <summary>
		/// Novu subscriberHash for the user's Dispatch app inbox subscriber ({DepartmentCode}_Dispatch_User_{userId}).
		/// Null when Novu is not configured.
		/// </summary>
		public string NovuDispatchSubscriberHash { get; set; }

		/// <summary>
		/// Users full name
		/// </summary>
		public string FullName { get; set; }

		/// <summary>
		/// Email address
		/// </summary>
		public string EmailAddress { get; set; }

		/// <summary>
		/// Department id
		/// </summary>
		public string DepartmentId { get; set; }

		/// <summary>
		/// Is the user a department admin
		/// </summary>
		public bool IsAdmin { get; set; }

		/// <summary>
		/// Can the user view PII
		/// </summary>
		public bool CanViewPII { get; set; }

		/// <summary>
		/// Can the user create calls
		/// </summary>
		public bool CanCreateCalls { get; set; }

		/// <summary>
		/// Can the user close calls: the Call_Update right (from the Create Call permission) and the Close Call
		/// permission. Department-wide: a Close Call permission locked to the user's group can still refuse a call
		/// that group was not dispatched to (CloseCall checks each call).
		/// </summary>
		public bool CanCloseCalls { get; set; }

		/// <summary>
		/// Can the user delete calls: the Call_Delete right (from the Create Call permission) and the Delete Call
		/// permission. Department-wide: a Delete Call permission locked to the user's group can still refuse a call
		/// that group was not dispatched to (DeleteCall checks each call).
		/// </summary>
		public bool CanDeleteCalls { get; set; }

		/// <summary>
		/// Can the user add a note
		/// </summary>
		public bool CanAddNote { get; set; }

		/// <summary>
		/// Can the user create messages
		/// </summary>
		public bool CanCreateMessage { get; set; }

		/// <summary>
		/// Can the user create/edit workflows
		/// </summary>
		public bool CanCreateWorkflow { get; set; }

		/// <summary>
		/// Can the user sign in to the Dispatch app. Dispatch exposes private command, unit and responder
		/// traffic, so departments can restrict it to admins or selected roles; defaults to everyone.
		/// </summary>
		public bool CanLoginToDispatchApp { get; set; }

		/// <summary>
		/// Can the user run incident command: sign in to the IC app, establish command, and work the boards
		/// where they hold incident capabilities (per board: IncidentRoles/GetMyCapabilities). Restrictable to
		/// admins or selected roles; defaults to everyone.
		/// </summary>
		public bool CanLoginToCommandApp { get; set; }

		/// <summary>
		/// Can the user read every command board in the department (Security &gt; View Command Boards). Without it
		/// a member still reads the boards of incidents they are on. Restrictable to admins or selected roles; with
		/// no setting of its own it follows <see cref="CanLoginToCommandApp"/>'s setting, and with neither, everyone.
		/// </summary>
		public bool CanViewCommandBoards { get; set; }

		/// <summary>
		/// Can the user manage workflow credentials
		/// </summary>
		public bool CanManageWorkflowCredentials { get; set; }

		/// <summary>
		/// Can the user view workflow runs
		/// </summary>
		public bool CanViewWorkflowRuns { get; set; }

		/// <summary>
		/// Workforce Pro Tasks is offered to the department (Workforce.Pro and Workforce.Tasks on): show the Tasks module. Each task's
		/// actions still come from its own Can flags (Tasks/GetTask).
		/// </summary>
		public bool TasksOffered { get; set; }

		/// <summary>
		/// The user holds a Workforce Pro seat in the department (shifts plan §12.4 rule 7). False when the add-on is not offered or the
		/// entitlement could not be read.
		/// </summary>
		public bool HoldsWorkforceProSeat { get; set; }

		/// <summary>
		/// The user may manage tasks: the add-on is licensed (not read-only), the user holds a seat and has the Manage tasks permission
		/// (the board, assigning to others, verifying). Navigation only; the server checks every action.
		/// </summary>
		public bool CanManageTasks { get; set; }

		/// <summary>
		/// The user may decide time off (Shifts SM4): they hold Approve Time Off, are a department admin, or approve under a time-off policy
		/// (group admins where the policy allows, or a policy's approver role), and the department's time-off flag is on. Navigation only
		/// (the approval queue); the server checks every decision. False when it could not be read.
		/// </summary>
		public bool CanApproveTimeOff { get; set; }

		/// <summary>
		/// The user may see every member's shift trade balances, record adjustments and forgive on a member's behalf (Shifts SM4): they hold
		/// Manage Trade Ledger or are a department admin, and the department's Shifts.TradeLedger flag is on. Navigation only (the Department
		/// ledger); the server checks every call. False when it could not be read.
		/// </summary>
		public bool CanManageTradeLedger { get; set; }

		/// <summary>
		/// The user may start emergency recalls and deployment polls and read their consoles (Shifts SM5): they hold Start Recall (151) or are a
		/// department admin, and the department's Shifts.Recall flag is on. Navigation only; every member answers their own recalls without it,
		/// and the server checks every call. False when it could not be read.
		/// </summary>
		public bool CanStartRecall { get; set; }

		/// <summary>
		/// The user may open, fill and cancel vacancies and run callback campaigns (Shifts SM5): they manage shifts for the department or a group
		/// (Manage Shifts or a department admin), and the department's Shifts.Vacancies flag is on. Navigation only; every member answers their
		/// own offers without it, and the server checks every call. False when it could not be read.
		/// </summary>
		public bool CanManageVacancies { get; set; }

		/// <summary>
		/// Shifts sharing (SM2): the user may create department calendar feeds, live roster links and station displays (Share Shift Rosters,
		/// permission 152, or a department admin; a group-locked holder over their own groups) and the Shifts module is on. Navigation only;
		/// every member manages their own calendar feed without it, and the server checks every call. False when it could not be read.
		/// </summary>
		public bool CanShareShiftRosters { get; set; }

		/// <summary>
		/// Workforce Pro SM6 Hiring Assistant is offered to the department (Workforce.Pro and Workforce.HiringAssistant on): members see their
		/// own ranking list places (CallbackLists/GetMyLists). False when it could not be read.
		/// </summary>
		public bool HiringAssistantOffered { get; set; }

		/// <summary>The Hiring Assistant add-on is in force (lists can change, ranked campaigns start); offered but not licensed: lists are read-only.</summary>
		public bool HiringAssistantLicensed { get; set; }

		/// <summary>
		/// The user may read the ranking lists, their ledger, snapshots and metrics (Manage Callback Lists, permission 156, or a department
		/// admin), also after a lapse. Navigation only; the server checks every call. False when it could not be read.
		/// </summary>
		public bool CanViewCallbackLists { get; set; }

		/// <summary>
		/// The user may manage ranking lists now: Manage Callback Lists (or a department admin), the add-on in force and the user's Workforce Pro
		/// seat. Forced hire needs this and Manage Vacancies on the vacancy. Navigation only; the server checks every call. False when it could
		/// not be read.
		/// </summary>
		public bool CanManageCallbackLists { get; set; }

		/// <summary>
		/// Groups in the department the user is a member of
		/// </summary>
		public List<GroupRightData> Groups { get; set; }
	}

	/// <summary>
	/// Object containting a group right assignemnt
	/// </summary>
	public class GroupRightData
	{
		/// <summary>
		/// Id of the group this right assignement is for
		/// </summary>
		public string GroupId { get; set; }

		/// <summary>
		/// Is the user a group admin
		/// </summary>
		public bool IsGroupAdmin { get; set; }
	}
}

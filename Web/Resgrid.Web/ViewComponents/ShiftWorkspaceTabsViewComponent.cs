using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models;
using Resgrid.Web.Helpers;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Web.ViewComponents
{
	/// <summary>
	/// The Shifts workspace tabs (shifts plan SM2 §5.2): one strip, rendered in the module-navigation slot of every Shifts page (the Shifts
	/// pages, the workspace pages and every Shifts sub-module shell), so the whole module reads as one workspace. Each tab is gated by the
	/// caller's rights and the sub-module's own flag; the new workspace pages (board, calendar, sign-ups, My schedule, the settings hub) only
	/// while Shifts.Workspace is on (staged rollout, not a classic fallback). Configuration pages (rotations, labor rules, roster settings,
	/// staffing automation, notification policy, sharing, static shifts, templates) sit behind one Settings tab when the workspace is on.
	/// </summary>
	public sealed class ShiftWorkspaceTabsViewComponent : ViewComponent
	{
		/// <summary>Tab keys of the pages that live under the Settings hub while the workspace is on.</summary>
		public static readonly IReadOnlyCollection<string> SettingsKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			ShiftWorkspaceTabKeys.Rotations, ShiftWorkspaceTabKeys.LaborRules, ShiftWorkspaceTabKeys.RosterSettings,
			ShiftWorkspaceTabKeys.StaffingAutomation, ShiftWorkspaceTabKeys.Notifications, ShiftWorkspaceTabKeys.MyNotifications,
			ShiftWorkspaceTabKeys.Sharing, ShiftWorkspaceTabKeys.Crews, ShiftWorkspaceTabKeys.Templates, ShiftWorkspaceTabKeys.Staffing,
			ShiftWorkspaceTabKeys.Settings
		};

		private readonly IFeatureToggleService _flags;
		private readonly IAuthorizationService _authorization;
		private readonly IDepartmentSettingsService _settings;
		private readonly IPersonnelRolesService _roles;
		private readonly ITimeOffService _timeOff;
		private readonly IShiftTradeLedgerService _tradeLedger;
		private readonly IShiftRotationService _rotations;
		private readonly IMemberAvailabilityService _availability;
		private readonly IVacancyService _vacancies;
		private readonly IRecallService _recall;
		private readonly IShiftCoverageService _coverage;
		private readonly ILaborRulesService _laborRules;
		private readonly IDispatchAccessService _dispatchAccess;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftWorkspace.ShiftWorkspace> _text;
		private readonly IDepartmentTerminology _terms;
		private readonly IShiftsService _shifts;
		private readonly IShiftPacksService _packs;
		private readonly ILaborAnalyticsService _laborAnalytics;

		public ShiftWorkspaceTabsViewComponent(IFeatureToggleService flags, IAuthorizationService authorization, IDepartmentSettingsService settings,
			IPersonnelRolesService roles, ITimeOffService timeOff, IShiftTradeLedgerService tradeLedger, IShiftRotationService rotations,
			IMemberAvailabilityService availability, IVacancyService vacancies, IRecallService recall, IShiftCoverageService coverage,
			ILaborRulesService laborRules, IDispatchAccessService dispatchAccess, IWorkforceProAccessService workforcePro,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftWorkspace.ShiftWorkspace> text, IDepartmentTerminology terms, IShiftsService shifts,
			IShiftPacksService packs, ILaborAnalyticsService laborAnalytics)
		{
			_laborAnalytics = laborAnalytics;
			_shifts = shifts;
			_packs = packs;
			_flags = flags;
			_authorization = authorization;
			_settings = settings;
			_roles = roles;
			_timeOff = timeOff;
			_tradeLedger = tradeLedger;
			_rotations = rotations;
			_availability = availability;
			_vacancies = vacancies;
			_recall = recall;
			_coverage = coverage;
			_laborRules = laborRules;
			_dispatchAccess = dispatchAccess;
			_workforcePro = workforcePro;
			_text = text;
			_terms = terms;
		}

		/// <param name="active">The page's tab key (<see cref="ShiftWorkspaceTabKeys"/>).</param>
		public async Task<IViewComponentResult> InvokeAsync(string active = null)
		{
			ShiftWorkspaceAccess access;
			try
			{
				access = await ReadAccessAsync();
			}
			catch (Exception ex)
			{
				// A failed read never hides the module: the pages every member has stay.
				Logging.LogException(ex, "The Shifts workspace tabs could not read every right; showing the basic tabs.");
				access = new ShiftWorkspaceAccess();
			}

			var shiftsName = await ShiftsNameAsync();
			return View("~/Areas/User/Views/ShiftWorkspace/_Tabs.cshtml", Build(access, active, shiftsName, key => _text[key].Value));
		}

		private async Task<string> ShiftsNameAsync()
		{
			try
			{
				return await _terms.NameAsync(DepartmentTerms.Shifts, _text["Ws.Tab.Shifts"].Value);
			}
			catch (Exception)
			{
				return _text["Ws.Tab.Shifts"].Value;
			}
		}

		private async Task<ShiftWorkspaceAccess> ReadAccessAsync()
		{
			var departmentId = ClaimsAuthorizationHelper.GetDepartmentId();
			var userId = ClaimsAuthorizationHelper.GetUserId();
			var access = new ShiftWorkspaceAccess
			{
				WorkspaceOn = await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, departmentId, true),
				IsDepartmentAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin(),
				CanCreateShift = ClaimsAuthorizationHelper.CanCreateShift()
			};

			var scope = await _authorization.GetShiftManagementScopeAsync(userId, departmentId) ?? ShiftManagementScope.None();
			access.IsSupervisor = scope.IsSupervisor;

			var roleIds = (await _roles.GetRolesForUserAsync(userId, departmentId) ?? new List<PersonnelRole>()).Select(x => x.PersonnelRoleId).ToList();
			var tradeSettings = await _settings.GetShiftTradeApproverSettingsAsync(departmentId) ?? ShiftTradeApproverSettings.Default();
			var authority = new ShiftTradeAuthority { UserId = userId, Scope = scope, Settings = tradeSettings, RoleIds = roleIds };
			access.HasApprovals = authority.HasApprovals;

			access.TimeOff = await _timeOff.IsEnabledAsync(departmentId);
			// The approvals inbox also holds time-off requests (ShiftScheduleController.ShellAsync's rule).
			var timeOffApprover = access.TimeOff && await _timeOff.CanApproveAnyAsync(departmentId, userId);
			if (!access.HasApprovals && timeOffApprover)
				access.HasApprovals = true;
			if (access.HasApprovals)
				access.PendingApprovals = await PendingApprovalsAsync(departmentId, userId, authority, timeOffApprover);
			access.TradeLedger = await _tradeLedger.IsEnabledAsync(departmentId);
			access.Rotations = await _rotations.IsEnabledAsync(departmentId);
			access.Availability = await _availability.IsEnabledAsync(departmentId);
			access.Callbacks = await _vacancies.IsEnabledAsync(departmentId);
			access.Recall = await _recall.IsEnabledAsync(departmentId);
			access.Coverage = await _coverage.IsEnabledAsync(departmentId) && (await _coverage.GetAccessAsync(departmentId, userId))?.CanView == true;
			var labor = await _laborRules.IsEnabledAsync(departmentId) ? await _laborRules.GetAccessAsync(departmentId, userId) : null;
			access.LaborRules = labor != null && labor.IsMember && labor.CanViewOverrides;
			access.DispatcherDesk = access.IsDepartmentAdmin || access.CanCreateShift || await _dispatchAccess.CanUseDispatchAsync(departmentId, userId);
			// SM9 segment packs (free): the tab shows when a pack is on and the caller may use one (members see their own activity points).
			access.Packs = (await _packs.GetAccessAsync(departmentId, userId))?.Any == true;

			if (await WorkforceProRequestGate.IsOfferedAsync(HttpContext, _workforcePro, departmentId))
			{
				access.ShiftLogs = await _flags.IsEnabledAsync(FeatureFlagKeys.WorkforceShiftLog, departmentId);
				access.TimePay = await _flags.IsEnabledAsync(FeatureFlagKeys.WorkforceTimecards, departmentId);
				access.Bids = await _flags.IsEnabledAsync(FeatureFlagKeys.WorkforceBids, departmentId);
				// SM9 labor analytics (Workforce Pro, a child of Workforce.Timecards): the service decides (flags, 155, pay setup, payroll export or approval).
				access.LaborAnalytics = access.TimePay && (await _laborAnalytics.GetAccessAsync(departmentId, userId))?.CanRead == true;
			}

			return access;
		}

		/// <summary>
		/// What waits for the caller on the Approvals tab: sign-ups in groups they manage, trades they approve (the dashboard approvals
		/// widget's rule) and time off they may decide. A failed read counts nothing (the tab still shows).
		/// </summary>
		private async Task<int> PendingApprovalsAsync(int departmentId, string userId, ShiftTradeAuthority authority, bool timeOffApprover)
		{
			try
			{
				var count = 0;
				if (authority.HasApprovals)
				{
					var shifts = (await _shifts.GetAllShiftsByDepartmentAsync(departmentId) ?? new List<Shift>())
						.Where(x => x != null && x.DepartmentId == departmentId).GroupBy(x => x.ShiftId).ToDictionary(x => x.Key, x => x.First());

					count += (await _shifts.GetPendingShiftSignupsAsync(departmentId) ?? new List<ShiftSignup>())
						.Count(x => x != null && shifts.TryGetValue(x.ShiftId, out var shift) && authority.Scope.CanManageShiftGroup(shift, x.DepartmentGroupId));
					count += (await _shifts.GetPendingTradesAsync(departmentId) ?? new List<ShiftSignupTrade>())
						.Count(x => x?.SourceShiftSignup != null && shifts.TryGetValue(x.SourceShiftSignup.ShiftId, out var shift) &&
						            authority.IsApprover(shift, x.SourceShiftSignup.DepartmentGroupId));
				}

				if (timeOffApprover)
					count += (await _timeOff.GetApprovalQueueAsync(departmentId, userId) ?? new List<TimeOffRequest>()).Count;

				return count;
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "The Shifts workspace tabs could not count pending approvals.");
				return 0;
			}
		}

		/// <summary>The tabs for <paramref name="access"/> with <paramref name="active"/> highlighted (pure; unit tested).</summary>
		public static ModuleTabsView Build(ShiftWorkspaceAccess access, string active, string shiftsName, Func<string, string> text)
		{
			access ??= new ShiftWorkspaceAccess();
			var current = access.WorkspaceOn && active != null && SettingsKeys.Contains(active) ? ShiftWorkspaceTabKeys.Settings : active;
			// "My shifts" is My schedule with the workspace on and Your shifts with it off (the trade pages name MySchedule either way).
			if (String.Equals(current, ShiftWorkspaceTabKeys.MySchedule, StringComparison.OrdinalIgnoreCase) && !access.WorkspaceOn)
				current = ShiftWorkspaceTabKeys.YourShifts;
			else if (String.Equals(current, ShiftWorkspaceTabKeys.YourShifts, StringComparison.OrdinalIgnoreCase) && access.WorkspaceOn)
				current = ShiftWorkspaceTabKeys.MySchedule;
			var tabs = new ModuleTabsView { Label = text("Ws.TabsLabel") };

			void Add(string key, string label, string icon, string controller, string action)
			{
				tabs.Tabs.Add(new ModuleTab(label, icon, controller, action, String.Equals(current, key, StringComparison.OrdinalIgnoreCase)));
			}

			if (access.WorkspaceOn)
			{
				if (access.IsSupervisor)
					Add(ShiftWorkspaceTabKeys.Board, text("Ws.Tab.Board"), "fa-th", "ShiftWorkspace", "Board");
				Add(ShiftWorkspaceTabKeys.Calendar, text("Ws.Tab.Calendar"), "fa-calendar", "ShiftSchedule", "Calendar");
				Add(ShiftWorkspaceTabKeys.Signups, text("Ws.Tab.Signups"), "fa-hand-paper-o", "ShiftSchedule", "Signups");
				Add(ShiftWorkspaceTabKeys.MySchedule, text("Ws.Tab.MySchedule"), "fa-user", "ShiftSchedule", "MySchedule");
				if (access.HasApprovals)
					AddApprovals("ShiftSchedule");
			}
			else
			{
				Add(ShiftWorkspaceTabKeys.YourShifts, text("Ws.Tab.YourShifts"), "fa-user", "Shifts", "YourShifts");
				if (access.HasApprovals)
					AddApprovals("Shifts");
			}

			// The Approvals tab carries what waits (shown as a badge, announced with its label).
			void AddApprovals(string controller)
			{
				Add(ShiftWorkspaceTabKeys.Approvals, text("Ws.Tab.Approvals"), "fa-check-square-o", controller, "Approvals");
				var tab = tabs.Tabs[tabs.Tabs.Count - 1];
				tab.Count = access.PendingApprovals > 0 ? access.PendingApprovals : (int?)null;
				tab.CountLabel = access.PendingApprovals > 0 ? String.Format(text("Ws.Tab.PendingCount"), access.PendingApprovals) : null;
			}

			Add(ShiftWorkspaceTabKeys.OnDuty, text("Ws.Tab.OnDuty"), "fa-users", "Shifts", "OnDuty");
			Add(ShiftWorkspaceTabKeys.Shifts, String.IsNullOrWhiteSpace(shiftsName) ? text("Ws.Tab.Shifts") : shiftsName, "fa-list", "Shifts", "Index");
			if (access.TimeOff)
				Add(ShiftWorkspaceTabKeys.TimeOff, text("Ws.Tab.TimeOff"), "fa-calendar-times-o", "ShiftTimeOff", "Index");
			if (access.TradeLedger)
				Add(ShiftWorkspaceTabKeys.Trades, text("Ws.Tab.Trades"), "fa-exchange", "ShiftTradeLedger", "Index");
			if (access.Callbacks)
				Add(ShiftWorkspaceTabKeys.Callbacks, text("Ws.Tab.Callbacks"), "fa-bullhorn", "ShiftCallbacks", "Index");
			if (access.Recall)
				Add(ShiftWorkspaceTabKeys.Recall, text("Ws.Tab.Recall"), "fa-bell", "ShiftRecall", "Index");
			if (access.Availability)
				Add(ShiftWorkspaceTabKeys.Availability, text("Ws.Tab.Availability"), "fa-calendar-check-o", "ShiftAvailability", "Index");
			if (access.Coverage)
				Add(ShiftWorkspaceTabKeys.Coverage, text("Ws.Tab.Coverage"), "fa-area-chart", "ShiftCoverage", "Index");
			if (access.Packs)
				Add(ShiftWorkspaceTabKeys.Packs, text("Ws.Tab.Packs"), "fa-cubes", "ShiftPacks", "Index");
			if (access.DispatcherDesk)
				Add(ShiftWorkspaceTabKeys.DispatcherDesk, text("Ws.Tab.DispatcherDesk"), "fa-headphones", "DispatcherDesk", "Index");
			if (access.ShiftLogs)
				Add(ShiftWorkspaceTabKeys.ShiftLogs, text("Ws.Tab.ShiftLogs"), "fa-book", "ShiftLogs", "Index");
			if (access.TimePay)
				Add(ShiftWorkspaceTabKeys.TimePay, text("Ws.Tab.TimePay"), "fa-clock-o", "TimePay", "Index");
			if (access.Bids)
				Add(ShiftWorkspaceTabKeys.Bids, text("Ws.Tab.Bids"), "fa-hand-paper-o", "ShiftBids", "Index");
			if (access.LaborAnalytics)
				Add(ShiftWorkspaceTabKeys.LaborAnalytics, text("Ws.Tab.LaborAnalytics"), "fa-line-chart", "LaborAnalytics", "Index");

			if (access.WorkspaceOn)
			{
				// One hub for configuration and personal settings (My notifications, calendar subscription): every member has something there.
				Add(ShiftWorkspaceTabKeys.Settings, text("Ws.Tab.Hub"), "fa-cog", "ShiftWorkspace", "Settings");
			}
			else
			{
				if (access.Rotations)
					Add(ShiftWorkspaceTabKeys.Rotations, text("Ws.Tab.Rotations"), "fa-refresh", "ShiftRotations", "Index");
				if (access.LaborRules)
					Add(ShiftWorkspaceTabKeys.LaborRules, text("Ws.Tab.LaborRules"), "fa-balance-scale", "LaborRules", "Index");
				Add(ShiftWorkspaceTabKeys.MyNotifications, text("Ws.Tab.MyNotifications"), "fa-bell-o", "ShiftNotifications", "Mine");
				if (access.IsDepartmentAdmin)
					Add(ShiftWorkspaceTabKeys.RosterSettings, text("Ws.Tab.Settings"), "fa-cog", "ShiftRosterSettings", "Index");
			}

			return tabs;
		}
	}

	/// <summary>What the caller may see in the Shifts workspace (read once per page by the tabs component and the settings hub).</summary>
	public sealed class ShiftWorkspaceAccess
	{
		public bool WorkspaceOn { get; set; }
		public bool IsDepartmentAdmin { get; set; }
		public bool CanCreateShift { get; set; }
		public bool IsSupervisor { get; set; }
		public bool HasApprovals { get; set; }
		/// <summary>Sign-ups, trades and time off waiting for the caller (the Approvals tab's badge).</summary>
		public int PendingApprovals { get; set; }
		public bool TimeOff { get; set; }
		public bool TradeLedger { get; set; }
		public bool Rotations { get; set; }
		public bool Availability { get; set; }
		public bool Callbacks { get; set; }
		public bool Recall { get; set; }
		public bool Coverage { get; set; }
		public bool LaborRules { get; set; }
		public bool DispatcherDesk { get; set; }
		public bool ShiftLogs { get; set; }
		public bool TimePay { get; set; }

		/// <summary>Workforce Pro SM8 bids and seniority: Workforce.Pro offered plus its Workforce.Bids child flag (the module decides read or write).</summary>
		public bool Bids { get; set; }
		/// <summary>SM9: a segment pack is on and the caller may use one.</summary>
		public bool Packs { get; set; }
		/// <summary>SM9: Workforce Pro labor analytics is on and the caller may read it.</summary>
		public bool LaborAnalytics { get; set; }
	}

	/// <summary>The tab key a Shifts page names as its own (ViewData["WorkspaceTab"] or the component's active argument).</summary>
	public static class ShiftWorkspaceTabKeys
	{
		public const string Board = "Board";
		public const string Calendar = "Calendar";
		public const string Signups = "Signups";
		public const string MySchedule = "MySchedule";
		public const string YourShifts = "YourShifts";
		public const string Approvals = "Approvals";
		public const string OnDuty = "OnDuty";
		public const string Shifts = "Shifts";
		public const string Crews = "Crews";
		public const string Templates = "Templates";
		public const string Staffing = "Staffing";
		public const string TimeOff = "TimeOff";
		public const string Trades = "Trades";
		public const string Callbacks = "Callbacks";
		public const string Recall = "Recall";
		public const string Rotations = "Rotations";
		public const string Availability = "Availability";
		public const string Coverage = "Coverage";
		public const string LaborRules = "LaborRules";
		public const string ShiftLogs = "ShiftLogs";
		public const string TimePay = "TimePay";
		public const string Bids = "Bids";
		public const string DispatcherDesk = "DispatcherDesk";
		public const string Sharing = "Sharing";
		public const string MyNotifications = "MyNotifications";
		public const string Notifications = "Notifications";
		public const string RosterSettings = "RosterSettings";
		public const string StaffingAutomation = "StaffingAutomation";
		public const string Settings = "Settings";
		/// <summary>SM9 segment packs (activity points, response objectives, ECC, EMS demand, EOC, deployment alerts).</summary>
		public const string Packs = "Packs";
		/// <summary>SM9 Workforce Pro labor analytics.</summary>
		public const string LaborAnalytics = "LaborAnalytics";
	}
}

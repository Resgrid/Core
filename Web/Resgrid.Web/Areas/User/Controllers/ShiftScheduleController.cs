using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.ShiftSchedule;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts workspace pages (shifts plan §5.2–5.3, SM2): the one calendar, the sign-up board, My schedule and the approvals inbox, each a
	/// React element inside the workspace shell, plus the shift-day feed they read (<see cref="Days"/>). Writes go to the existing v4 endpoints
	/// through the web BFF (sign-up, withdraw, waitlist, reviews, time-off decisions, labor-rule checks), which re-check every rule. Every page
	/// 404s while the Shifts module or the Shifts.Workspace flag is off; the feed only needs the module, so the calendar on the classic pages
	/// keeps working during a staged rollout.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ShiftScheduleController : SecureBaseController
	{

		public const string CalendarSection = "Calendar";
		public const string SignupsSection = "Signups";
		public const string MyScheduleSection = "MySchedule";
		public const string ApprovalsSection = "Approvals";

		/// <summary>Coverage alerts are read at most this far ahead (IShiftCoverageService caps the read at 31 days).</summary>
		public const int MaxAlertDays = 31;

		/// <summary>The sign-up board offers the waitlist of a full group (agent B's v4 routes, allowlisted on the web BFF).</summary>
		public const bool WaitlistEnabled = true;

		/// <summary>The resx key prefixes each page hands to its element (its own, the shared ones).</summary>
		public static readonly IReadOnlyDictionary<string, string[]> StringPrefixes = new Dictionary<string, string[]>
		{
			[CalendarSection] = new[] { "Schedule.", "Calendar.", "Coverage." },
			[SignupsSection] = new[] { "Schedule.", "Signups.", "Coverage." },
			[MyScheduleSection] = new[] { "Schedule.", "MySchedule." },
			[ApprovalsSection] = new[] { "Schedule.", "Approvals." }
		};

		private readonly IShiftsService _shifts;
		private readonly IShiftStaffingService _staffing;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly Model.Services.IAuthorizationService _authorization;
		private readonly IDepartmentSettingsService _settings;
		private readonly IFeatureToggleService _flags;
		private readonly ITimeOffService _timeOff;
		private readonly ILaborRulesService _labor;
		private readonly IVacancyService _vacancies;
		private readonly IShiftCoverageService _coverage;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftWorkspace.ShiftWorkspace> _text;

		private Department _department;
		private ShiftManagementScope _scope;
		private ShiftTradeAuthority _authority;
		private List<TimeOffRequest> _timeOffQueue;
		private bool? _timeOffEnabled;

		public ShiftScheduleController(IShiftsService shifts, IShiftStaffingService staffing, IDepartmentsService departments, IDepartmentGroupsService groups,
			IPersonnelRolesService roles, Model.Services.IAuthorizationService authorization, IDepartmentSettingsService settings, IFeatureToggleService flags,
			ITimeOffService timeOff, ILaborRulesService labor, IVacancyService vacancies, IShiftCoverageService coverage,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftWorkspace.ShiftWorkspace> text)
		{
			_shifts = shifts;
			_staffing = staffing;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_authorization = authorization;
			_settings = settings;
			_flags = flags;
			_timeOff = timeOff;
			_labor = labor;
			_vacancies = vacancies;
			_coverage = coverage;
			_text = text;
		}

		// ---------------------------------------------------------------- request plumbing

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			if (!SettingsHelper.IsShiftsEnabled())
			{
				context.Result = NotFound();
				return;
			}

			var action = context.RouteData?.Values["action"]?.ToString();
			if (!string.Equals(action, nameof(Days), StringComparison.OrdinalIgnoreCase))
			{
				if (!await IsWorkspaceEnabledAsync())
				{
					// SM2 direct replace, flag off: My schedule and Approvals open the classic pages they replace, so links to them keep
					// working; the other pages are 404.
					var classic = Microsoft.AspNetCore.Http.HttpMethods.IsGet(Request?.Method ?? "")
						? Resgrid.Web.Filters.ShiftsWorkspaceRoutes.ToClassic("ShiftSchedule", action, Resgrid.Web.Filters.ShiftsWorkspaceRoutes.QueryOf(Request))
						: null;
					context.Result = classic != null ? Resgrid.Web.Filters.ShiftsWorkspaceRoutes.Redirect(classic) : NotFound();
					return;
				}
			}

			await next();
		}

		/// <summary>The Shifts.Workspace flag (seeded on; fails closed).</summary>
		[NonAction]
		public async Task<bool> IsWorkspaceEnabledAsync()
		{
			try
			{
				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, DepartmentId, true);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Resgrid.Framework.Logging.LogException(ex, "Shifts workspace: the flag could not be read; the pages are hidden.");
				return false;
			}
		}

		private async Task<Department> DepartmentAsync() => _department ??= await _departments.GetDepartmentByIdAsync(DepartmentId, false);

		private async Task<ShiftManagementScope> ScopeAsync() =>
			_scope ??= await _authorization.GetShiftManagementScopeAsync(UserId, DepartmentId) ?? ShiftManagementScope.None();

		private async Task<ShiftTradeAuthority> AuthorityAsync()
		{
			if (_authority != null)
				return _authority;

			var roles = await _roles.GetRolesForUserAsync(UserId, DepartmentId) ?? new List<PersonnelRole>();
			_authority = new ShiftTradeAuthority
			{
				UserId = UserId,
				Scope = await ScopeAsync(),
				Settings = await _settings.GetShiftTradeApproverSettingsAsync(DepartmentId) ?? ShiftTradeApproverSettings.Default(),
				RoleIds = roles.Where(x => x != null).Select(x => x.PersonnelRoleId).Distinct().ToList()
			};
			return _authority;
		}

		private async Task<bool> TimeOffEnabledAsync() => _timeOffEnabled ??= await SafeAsync(() => _timeOff.IsEnabledAsync(DepartmentId), false);

		private async Task<List<TimeOffRequest>> TimeOffQueueAsync()
		{
			if (_timeOffQueue != null)
				return _timeOffQueue;

			_timeOffQueue = await TimeOffEnabledAsync()
				? await SafeAsync(() => _timeOff.GetApprovalQueueAsync(DepartmentId, UserId), new List<TimeOffRequest>()) ?? new List<TimeOffRequest>()
				: new List<TimeOffRequest>();
			return _timeOffQueue;
		}

		/// <summary>A sub-module that cannot answer (its flag table, its policy read) hides its part of a page instead of failing the page.</summary>
		private static async Task<T> SafeAsync<T>(Func<Task<T>> read, T fallback)
		{
			try
			{
				return await read();
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Resgrid.Framework.Logging.LogException(ex, "Shifts workspace: a sub-module read failed; its part of the page is hidden.");
				return fallback;
			}
		}

		/// <summary>Whether the approvals inbox opens (the workspace tab uses the same rule): trade authority or a supervisor scope, or time off the member decides.</summary>
		[NonAction]
		public async Task<ShiftScheduleShellView> ShellAsync()
		{
			var authority = await AuthorityAsync();
			var queue = await TimeOffQueueAsync();
			var timeOffApprover = queue.Count > 0 || (await TimeOffEnabledAsync() && await SafeAsync(() => _timeOff.CanApproveAnyAsync(DepartmentId, UserId), false));

			return new ShiftScheduleShellView
			{
				ShowApprovals = authority.HasApprovals || timeOffApprover
			};
		}

		private string L(string key) => _text[key].Value;

		// ---------------------------------------------------------------- pages

		/// <summary>The one calendar: month, week, day and agenda of shift days with their fill state (replaces FullCalendar on shift pages).</summary>
		[HttpGet]
		public async Task<IActionResult> Calendar(int? shiftId = null)
		{
			var page = await PageAsync(CalendarSection, "Calendar.Title", "Calendar.Subtitle", "rg-shifts-calendar");
			page.Config.ShiftId = shiftId > 0 ? shiftId.Value : 0;
			return View("Page", page);
		}

		/// <summary>The sign-up board: open shift days with needs by group and role; sign up, withdraw, waitlist.</summary>
		[HttpGet]
		public async Task<IActionResult> Signups()
		{
			return View("Page", await PageAsync(SignupsSection, "Signups.Title", "Signups.Subtitle", "rg-shift-signup-board"));
		}

		/// <summary>
		/// The member's own upcoming days (shifts, static crews, trades, time off and callback offers), the days they were removed from or
		/// refused for (<see cref="MyRemoved"/>) and their history of past days (<see cref="MyHistory"/>).
		/// </summary>
		[HttpGet]
		public async Task<IActionResult> MySchedule()
		{
			return View("Page", await PageAsync(MyScheduleSection, "MySchedule.Title", "MySchedule.Subtitle", "rg-shift-my-schedule"));
		}

		/// <summary>One inbox of pending sign-ups, trades and time off the member may decide.</summary>
		[HttpGet]
		public async Task<IActionResult> Approvals()
		{
			if (!(await ShellAsync()).ShowApprovals)
				return NotFound();

			return View("Page", await PageAsync(ApprovalsSection, "Approvals.Title", "Approvals.Subtitle", "rg-shift-approvals"));
		}

		internal async Task<ShiftSchedulePageView> PageAsync(string section, string titleKey, string subtitleKey, string element)
		{
			return new ShiftSchedulePageView
			{
				Section = section,
				Title = L(titleKey),
				Subtitle = L(subtitleKey),
				Element = element,
				LoadingText = L("Schedule.Loading"),
				Strings = StringsFor(section),
				Config = await ConfigAsync()
			};
		}

		internal Dictionary<string, string> StringsFor(string section) => StringsFrom(_text, section);

		/// <summary>
		/// Every key under the page's prefixes, in the member's language (the element falls back to English for a missing key). Public for the
		/// calendar partial on the classic Shifts pages.
		/// </summary>
		public static Dictionary<string, string> StringsFrom(IStringLocalizer localizer, string section)
		{
			var prefixes = StringPrefixes.TryGetValue(section, out var list) ? list : Array.Empty<string>();
			var strings = new Dictionary<string, string>(StringComparer.Ordinal);

			IEnumerable<LocalizedString> all;
			try
			{
				all = localizer?.GetAllStrings(true) ?? Enumerable.Empty<LocalizedString>();
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Resgrid.Framework.Logging.LogException(ex, "Shifts workspace: strings could not be read; the page shows English.");
				return strings;
			}

			foreach (var entry in all)
			{
				if (entry == null || string.IsNullOrEmpty(entry.Name) || strings.ContainsKey(entry.Name))
					continue;
				if (prefixes.Any(p => entry.Name.StartsWith(p, StringComparison.Ordinal)))
					strings[entry.Name] = entry.Value;
			}

			return strings;
		}

		internal async Task<ShiftScheduleClientConfig> ConfigAsync()
		{
			var department = await DepartmentAsync();
			var localNow = department != null ? DateTime.UtcNow.TimeConverter(department) : DateTime.UtcNow;
			var authority = await AuthorityAsync();
			var timeOff = await TimeOffEnabledAsync();
			var queue = await TimeOffQueueAsync();
			var vacancies = await SafeAsync(() => _vacancies.IsEnabledAsync(DepartmentId), false);
			var coverageAccess = await SafeAsync(() => _coverage.GetAccessAsync(DepartmentId, UserId), null);
			var culture = CultureInfo.CurrentUICulture;

			return new ShiftScheduleClientConfig
			{
				DepartmentId = DepartmentId,
				DaysUrl = Url?.Action(nameof(Days), "ShiftSchedule", new { area = "User" }) ?? "/User/ShiftSchedule/Days",
				HistoryUrl = Url?.Action(nameof(MyHistory), "ShiftSchedule", new { area = "User" }) ?? "/User/ShiftSchedule/MyHistory",
				RemovedUrl = Url?.Action(nameof(MyRemoved), "ShiftSchedule", new { area = "User" }) ?? "/User/ShiftSchedule/MyRemoved",
				// The workspace day page (SM2 direct replace: it opens the classic day page while the flag is off). Signing up happens there too.
				DayUrl = (Url?.Action("Day", "ShiftWorkspace", new { area = "User" }) ?? "/User/ShiftWorkspace/Day") + "?shiftDayId={id}",
				StaticDayUrl = (Url?.Action("ViewDay", "Workshifts", new { area = "User" }) ?? "/User/Workshifts/ViewDay") + "?dayId={id}",
				SignupDayUrl = (Url?.Action("Day", "ShiftWorkspace", new { area = "User" }) ?? "/User/ShiftWorkspace/Day") + "?shiftDayId={id}",
				// "Subscribe to my shifts" is agent S's sharing page; "My shift notifications" is agent N's member preferences page.
				SubscribeUrl = Url?.Action("Index", "ShiftSharing", new { area = "User" }) ?? "/User/ShiftSharing/Index",
				NotificationsUrl = Url?.Action("Mine", "ShiftNotifications", new { area = "User" }) ?? "/User/ShiftNotifications/Mine",
				TimeOffNewUrl = timeOff ? Url?.Action("New", "ShiftTimeOff", new { area = "User" }) ?? "/User/ShiftTimeOff/New" : string.Empty,
				TimeOffDetailUrl = timeOff ? (Url?.Action("Detail", "ShiftTimeOff", new { area = "User" }) ?? "/User/ShiftTimeOff/Detail") + "/{id}" : string.Empty,
				TradeUrl = (Url?.Action("ProcessTrade", "Shifts", new { area = "User" }) ?? "/User/Shifts/ProcessTrade") + "?shiftSignupTradeId={id}",
				FinishTradeUrl = (Url?.Action("FinishTrade", "Shifts", new { area = "User" }) ?? "/User/Shifts/FinishTrade") + "?shiftSignupTradeId={id}",
				OffersUrl = vacancies ? Url?.Action("MyOffers", "ShiftCallbacks", new { area = "User" }) ?? "/User/ShiftCallbacks/MyOffers" : string.Empty,
				CalendarUrl = Url?.Action(nameof(Calendar), "ShiftSchedule", new { area = "User" }) ?? "/User/ShiftSchedule/Calendar",
				SignupsUrl = Url?.Action(nameof(Signups), "ShiftSchedule", new { area = "User" }) ?? "/User/ShiftSchedule/Signups",
				MyScheduleUrl = Url?.Action(nameof(MySchedule), "ShiftSchedule", new { area = "User" }) ?? "/User/ShiftSchedule/MySchedule",
				Culture = culture.Name,
				Rtl = culture.TextInfo.IsRightToLeft,
				TimeZone = department?.TimeZone ?? string.Empty,
				IanaTimeZone = IanaZone(department),
				OffsetMinutes = department != null ? (int)Math.Round(TimeConverterHelper.GetOffsetForDepartment(department).TotalMinutes) : 0,
				Use24HourTime = department?.Use24HourTime == true,
				TodayLocal = ShiftScheduleDays.DayText(localNow.Date),
				NowLocal = ShiftScheduleDays.LocalText(localNow),
				LaborRules = await SafeAsync(() => _labor.IsEnabledAsync(DepartmentId), false),
				TimeOff = timeOff,
				Vacancies = vacancies,
				Coverage = coverageAccess?.CanView == true,
				// Full groups offer the waitlist (agent B, v4 ShiftRosterChanges JoinWaitlist / LeaveWaitlist, Shift_View).
				Waitlist = WaitlistEnabled,
				IsSupervisor = authority.Scope?.IsSupervisor == true,
				HasShiftApprovals = authority.HasApprovals,
				HasTimeOffApprovals = queue.Count > 0 || (timeOff && await SafeAsync(() => _timeOff.CanApproveAnyAsync(DepartmentId, UserId), false))
			};
		}

		/// <summary>The department zone as an IANA id (Pacific when unset, like every department-time conversion; UTC when unknown).</summary>
		public static string IanaZone(Department department)
		{
			var stored = string.IsNullOrWhiteSpace(department?.TimeZone) ? "Pacific Standard Time" : department.TimeZone;
			return Resgrid.Services.Dashboard.Widgets.Awareness.ClockWidgetProvider.ToIana(stored);
		}

		// ---------------------------------------------------------------- feed

		/// <summary>
		/// Shift days and static shift days on department-local dates <paramref name="start"/>..<paramref name="end"/> (yyyy-MM-dd, inclusive,
		/// at most <see cref="ShiftScheduleDays.MaxRangeDays"/> days; default a week back for six weeks), with fill state, needs by group and
		/// role, and the caller's own state. Times are department wall-clock strings. Needs only Shift_View and the Shifts module (not the
		/// workspace flag): the calendar on the classic Shifts pages reads it too. 503 when the roster cannot be read (never an empty roster).
		/// </summary>
		[HttpGet]
		public async Task<IActionResult> Days(string start = null, string end = null, int? shiftId = null)
		{
			var department = await DepartmentAsync();
			if (department == null)
				return NotFound();

			var localNow = DateTime.UtcNow.TimeConverter(department);
			var (first, last) = ShiftScheduleDays.Range(start, end, localNow.Date);

			List<ShiftDaySchedule> schedules;
			try
			{
				schedules = await _shifts.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, first, last, shiftId > 0 ? shiftId : null) ?? new List<ShiftDaySchedule>();
			}
			catch (RosterUnavailableException)
			{
				Response.StatusCode = 503;
				return Json(new { Error = L("Schedule.LoadError") });
			}

			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
				.Where(x => x != null).GroupBy(x => x.DepartmentGroupId).ToDictionary(x => x.Key, x => x.First().Name ?? string.Empty);
			var roles = (await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>())
				.Where(x => x != null).GroupBy(x => x.PersonnelRoleId).ToDictionary(x => x.Key, x => x.First().Name ?? string.Empty);
			var myRoles = await _roles.GetRolesForUserAsync(UserId, DepartmentId) ?? new List<PersonnelRole>();

			var result = new ShiftScheduleDaysJson
			{
				TimeZone = department.TimeZone ?? string.Empty,
				IanaTimeZone = IanaZone(department),
				OffsetMinutes = (int)Math.Round(TimeConverterHelper.GetOffsetForDepartment(department).TotalMinutes),
				Use24HourTime = department.Use24HourTime == true,
				TodayLocal = ShiftScheduleDays.DayText(localNow.Date),
				NowLocal = ShiftScheduleDays.LocalText(localNow),
				From = ShiftScheduleDays.DayText(first),
				To = ShiftScheduleDays.DayText(last),
				MyRoleIds = myRoles.Where(x => x != null).Select(x => x.PersonnelRoleId).Distinct().OrderBy(x => x).ToList()
			};

			foreach (var schedule in schedules.Where(x => x?.Shift != null && x.Day != null && x.Shift.DepartmentId == DepartmentId))
				result.Days.Add(ShiftScheduleDays.FromSchedule(schedule, UserId, localNow, groups, roles));

			// Static shifts (SF-26) when no single shift is asked for.
			if (!(shiftId > 0))
				result.Days.AddRange(await StaticDaysAsync(first, last, localNow));

			// Coverage alerts (SM4) for members who may see coverage: the open shortfall per shift day, from today on.
			var access = await SafeAsync(() => _coverage.GetAccessAsync(DepartmentId, UserId), null);
			if (access?.CanView == true && last >= localNow.Date)
			{
				var daysAhead = Math.Min(MaxAlertDays, (int)(last - localNow.Date).TotalDays + 1);
				var lookAhead = await SafeAsync(() => _coverage.GetOpenAlertsForUserAsync(DepartmentId, UserId, daysAhead), null);
				if (lookAhead != null)
				{
					result.CoverageVisible = true;
					var shortfalls = (lookAhead.OpenAlerts ?? new List<Resgrid.Model.ShiftCoverageAlert>())
						.Where(x => x != null)
						.GroupBy(x => x.ShiftDayId)
						.ToDictionary(x => x.Key, x => x.Sum(a => a.Shortfall));
					foreach (var day in result.Days.Where(x => x.ShiftDayId.HasValue))
						if (shortfalls.TryGetValue(day.ShiftDayId.Value, out var shortfall))
							day.AlertShortfall = shortfall;
				}
			}

			result.Days = result.Days.OrderBy(x => x.Start, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

			var shifts = await _shifts.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>();
			result.Shifts = shifts.Where(x => x != null && x.DepartmentId == DepartmentId)
				.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(x => new ShiftScheduleOptionJson { Id = x.ShiftId.ToString(CultureInfo.InvariantCulture), Name = x.Name, Color = x.Color })
				.ToList();
			foreach (var workshift in result.Days.Where(x => x.Kind == 2).GroupBy(x => x.WorkshiftId).OrderBy(x => x.First().Name, StringComparer.CurrentCultureIgnoreCase))
				result.Shifts.Add(new ShiftScheduleOptionJson { Id = "w:" + workshift.Key, Name = workshift.First().Name, Color = workshift.First().Color });

			var groupIds = new HashSet<int>(shifts.Where(x => x?.Groups != null).SelectMany(x => x.Groups).Where(x => x != null).Select(x => x.DepartmentGroupId));
			foreach (var id in result.Days.SelectMany(x => x.GroupIds))
				groupIds.Add(id);
			result.Groups = groupIds.Where(groups.ContainsKey)
				.Select(id => new ShiftScheduleOptionJson { Id = id.ToString(CultureInfo.InvariantCulture), Name = groups[id] })
				.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
				.ToList();

			return Json(result);
		}

		/// <summary>Static shift (workshift) days whose department-local date is within <paramref name="first"/>..<paramref name="last"/>.</summary>
		private async Task<List<ShiftScheduleDayJson>> StaticDaysAsync(DateTime first, DateTime last, DateTime localNow)
		{
			var statics = await _staffing.GetStaffingForRangeAsync(DepartmentId, first, last.AddDays(1), workshiftsOnly: true) ?? new List<ShiftDayStaffing>();

			return statics
				.Where(x => x != null && x.ShiftType == StaffedShiftTypes.Workshift && !string.IsNullOrWhiteSpace(x.WorkshiftDayId))
				.Where(x => x.Day.Date >= first && x.Day.Date <= last)
				.Select(x => ShiftScheduleDays.FromStatic(x, UserId, localNow))
				.ToList();
		}

		// ---------------------------------------------------------------- My schedule: history and removed days

		/// <summary>
		/// One page of the caller's past days for My schedule, paged backwards (<see cref="ShiftScheduleDays.HistoryPage"/>: 30 department-local
		/// days ending on <paramref name="end"/>, default today, at most a year back): shift days the caller was on (on duty, or off on leave)
		/// and static shifts they staffed, once the day is over, newest first. Same source as the upcoming days (the roster resolver through
		/// the shift-day schedules). 503 when the roster cannot be read.
		/// </summary>
		[HttpGet]
		public async Task<IActionResult> MyHistory(string end = null)
		{
			var department = await DepartmentAsync();
			if (department == null)
				return NotFound();

			var localNow = DateTime.UtcNow.TimeConverter(department);
			var (first, last, older) = ShiftScheduleDays.HistoryPage(end, localNow.Date);

			List<ShiftDaySchedule> schedules;
			try
			{
				schedules = await _shifts.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, first, last) ?? new List<ShiftDaySchedule>();
			}
			catch (RosterUnavailableException)
			{
				Response.StatusCode = 503;
				return Json(new { Error = L("Schedule.LoadError") });
			}

			var days = schedules
				.Where(x => x?.Shift != null && x.Day != null && x.Shift.DepartmentId == DepartmentId)
				.Select(x => ShiftScheduleDays.FromSchedule(x, UserId, localNow, null, null))
				.Concat(await StaticDaysAsync(first, last, localNow))
				.Where(ShiftScheduleDays.InHistory)
				.ToList();

			// History rows show the day and the caller's state only; needs by group are the calendar's.
			foreach (var day in days)
			{
				day.Groups.Clear();
				day.GroupIds.Clear();
			}

			return Json(new ShiftScheduleHistoryJson
			{
				TodayLocal = ShiftScheduleDays.DayText(localNow.Date),
				From = ShiftScheduleDays.DayText(first),
				To = ShiftScheduleDays.DayText(last),
				Older = older.HasValue ? ShiftScheduleDays.DayText(older.Value) : null,
				MaxDaysBack = ShiftScheduleDays.HistoryMaxDaysBack,
				Days = days
					.OrderByDescending(x => x.Start, StringComparer.Ordinal)
					.ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
					.ToList()
			});
		}

		/// <summary>
		/// The days the caller was taken off or turned down for, from a week back to 90 days ahead (department-local): the classic Your shifts
		/// list, by the same rule (<see cref="RemovedShiftDays"/>: waitlist rows and days the caller is back on are not listed). 503 when the
		/// roster cannot be read.
		/// </summary>
		[HttpGet]
		public async Task<IActionResult> MyRemoved()
		{
			var department = await DepartmentAsync();
			if (department == null)
				return NotFound();

			var localNow = DateTime.UtcNow.TimeConverter(department);
			var (first, last) = RemovedShiftDays.Window(localNow.Date);

			List<ShiftDaySchedule> schedules;
			try
			{
				schedules = await _shifts.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, first, last) ?? new List<ShiftDaySchedule>();
			}
			catch (RosterUnavailableException)
			{
				Response.StatusCode = 503;
				return Json(new { Error = L("Schedule.LoadError") });
			}

			var removed = RemovedShiftDays.ForMember(schedules, UserId, DepartmentId);
			var groups = removed.Count == 0
				? new Dictionary<int, string>()
				: (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
					.Where(x => x != null).GroupBy(x => x.DepartmentGroupId).ToDictionary(x => x.Key, x => x.First().Name ?? string.Empty);

			return Json(new ShiftScheduleRemovedJson
			{
				TodayLocal = ShiftScheduleDays.DayText(localNow.Date),
				From = ShiftScheduleDays.DayText(first),
				To = ShiftScheduleDays.DayText(last),
				DaysAhead = RemovedShiftDays.DaysAhead,
				Days = removed.Select(x => ShiftScheduleDays.FromRemoved(x, localNow, groups)).ToList()
			});
		}
	}
}

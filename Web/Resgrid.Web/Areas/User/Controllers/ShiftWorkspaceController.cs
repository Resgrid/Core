using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftWorkspace;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.ShiftWorkspace;
using Resgrid.Web.Helpers;
using Resgrid.Web.ViewComponents;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts workspace pages for supervisors (shifts plan §5.2–5.3, SM2): the roster board, a day, the one-page shift editor, static shift
	/// crews, roster templates and the settings hub. The board, day and crews pages are React elements over the v4 ShiftBoard API (web BFF);
	/// the editor posts to the v4 Shifts writes; templates run through IShiftRosterChangesService here. Every page 404s while the Shifts module
	/// or the Shifts.Workspace flag is off, except Index, which then opens the classic Shifts page.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	public sealed class ShiftWorkspaceController : SecureBaseController
	{
		/// <summary>The resx key prefixes the W1 elements read (board, day view, editor, crews share one dictionary).</summary>
		public static readonly string[] ElementPrefixes = { "Board.", "Day.", "Editor.", "Crews." };

		/// <summary>Most days one template apply covers (the roster-change service caps a request the same way).</summary>
		public const int MaxTemplateDays = 31;

		/// <summary>Static shifts whose units are listed by name (one read each); the rest show without.</summary>
		public const int MaxCrewUnitReads = 50;

		private static readonly string[] Views = { "day", "week", "period", "4weeks" };

		private readonly IShiftsService _shifts;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly Model.Services.IAuthorizationService _authorization;
		private readonly IFeatureToggleService _flags;
		private readonly IShiftPositionsService _positions;
		private readonly IShiftRotationService _rotations;
		private readonly IUnitsService _units;
		private readonly IWorkShiftsService _workshifts;
		private readonly IShiftRosterChangesService _rosterChanges;
		private readonly ILaborRulesService _laborRules;
		private readonly IDepartmentSettingsService _settings;
		private readonly IEventAggregator _eventAggregator;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftWorkspace.ShiftWorkspace> _text;

		private Department _department;
		private ShiftManagementScope _scope;

		public ShiftWorkspaceController(IShiftsService shifts, IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles,
			Model.Services.IAuthorizationService authorization, IFeatureToggleService flags, IShiftPositionsService positions, IShiftRotationService rotations,
			IUnitsService units, IWorkShiftsService workshifts, IShiftRosterChangesService rosterChanges, ILaborRulesService laborRules,
			IDepartmentSettingsService settings, IEventAggregator eventAggregator,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftWorkspace.ShiftWorkspace> text)
		{
			_shifts = shifts;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_authorization = authorization;
			_flags = flags;
			_positions = positions;
			_rotations = rotations;
			_units = units;
			_workshifts = workshifts;
			_rosterChanges = rosterChanges;
			_laborRules = laborRules;
			_settings = settings;
			_eventAggregator = eventAggregator;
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
			if (!string.Equals(action, nameof(Index), StringComparison.OrdinalIgnoreCase) && !await IsWorkspaceEnabledAsync())
			{
				// SM2 direct replace, flag off: a page that replaces a classic one (Day, Editor) opens the classic page, so links to it
				// (emails, notices, widgets) keep working; the rest are 404.
				var classic = Microsoft.AspNetCore.Http.HttpMethods.IsGet(Request?.Method ?? "") ? Resgrid.Web.Filters.ShiftsWorkspaceRoutes.ToClassic("ShiftWorkspace", action, Resgrid.Web.Filters.ShiftsWorkspaceRoutes.QueryOf(Request)) : null;
				context.Result = classic != null ? Resgrid.Web.Filters.ShiftsWorkspaceRoutes.Redirect(classic) : NotFound();
				return;
			}

			await next();
		}

		/// <summary>The Shifts.Workspace flag (seeded on; fails closed).</summary>
		private async Task<bool> IsWorkspaceEnabledAsync()
		{
			try
			{
				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, DepartmentId, true);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts workspace: the flag could not be read; the pages are hidden.");
				return false;
			}
		}

		private async Task<Department> DepartmentAsync() => _department ??= await _departments.GetDepartmentByIdAsync(DepartmentId, false);

		private async Task<ShiftManagementScope> ScopeAsync() =>
			_scope ??= await _authorization.GetShiftManagementScopeAsync(UserId, DepartmentId) ?? ShiftManagementScope.None();

		private async Task<DateTime> LocalTodayAsync()
		{
			var department = await DepartmentAsync();
			return department != null ? DateTime.UtcNow.TimeConverter(department).Date : DateTime.UtcNow.Date;
		}

		private bool HasShiftClaim(string action) => User.HasClaim(ResgridClaimTypes.Resources.Shift, action);

		private string L(string key) => _text[key].Value;

		private async Task<RosterChangeActor> ActorAsync() => new RosterChangeActor
		{
			DepartmentId = DepartmentId,
			UserId = UserId,
			Scope = await ScopeAsync(),
			IpAddress = IpAddressHelper.GetRequestIP(Request, true),
			UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}"
		};

		/// <summary>Every key under <see cref="ElementPrefixes"/> in the member's language (the elements fall back to English per key).</summary>
		public static Dictionary<string, string> StringsFrom(IStringLocalizer localizer, IEnumerable<string> prefixes)
		{
			var strings = new Dictionary<string, string>(StringComparer.Ordinal);
			var list = (prefixes ?? Enumerable.Empty<string>()).ToArray();

			IEnumerable<LocalizedString> all;
			try
			{
				all = localizer?.GetAllStrings(true) ?? Enumerable.Empty<LocalizedString>();
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts workspace: strings could not be read; the page shows English.");
				return strings;
			}

			foreach (var item in all)
			{
				if (item == null || item.ResourceNotFound || !list.Any(p => item.Name.StartsWith(p, StringComparison.Ordinal)))
					continue;
				strings[item.Name] = item.Value;
			}

			return strings;
		}

		private T Element<T>(T view) where T : ShiftWorkspaceElementView
		{
			view.Strings = StringsFrom(_text, ElementPrefixes);
			view.DepartmentId = DepartmentId;
			view.Culture = CultureInfo.CurrentUICulture.Name;
			view.LoadingText = L("Board.Loading");
			return view;
		}

		/// <summary>yyyy-MM-dd only (the department's calendar).</summary>
		public static bool TryParseDate(string text, out DateTime date) =>
			DateTime.TryParseExact(text ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

		private static string Iso(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

		// ---------------------------------------------------------------- pages

		/// <summary>The left navigation's Shifts entry: the board for supervisors, My schedule for members; the classic page while the flag is off.</summary>
		[HttpGet]
		public async Task<IActionResult> Index()
		{
			if (!await IsWorkspaceEnabledAsync())
				return RedirectToAction("Index", "Shifts", new { area = "User" });

			if ((await ScopeAsync()).IsSupervisor)
				return RedirectToAction(nameof(Board));

			return RedirectToAction("MySchedule", "ShiftSchedule", new { area = "User" });
		}

		[HttpGet]
		public async Task<IActionResult> Board(string date = null, string view = null, int? shiftId = null, int? groupId = null)
		{
			var scope = await ScopeAsync();
			var model = Element(new ShiftWorkspaceBoardView
			{
				Date = TryParseDate(date, out var parsed) ? Iso(parsed) : "",
				View = Views.Contains(view ?? "", StringComparer.OrdinalIgnoreCase) ? view.ToLowerInvariant() : (scope.IsSupervisor ? "week" : "day"),
				ShiftId = shiftId > 0 ? shiftId : null,
				GroupId = groupId > 0 ? groupId : null,
				DayUrl = Url.Action(nameof(Day), "ShiftWorkspace", new { area = "User" }),
				CanCreateShift = ClaimsAuthorizationHelper.CanCreateShift() && (scope.IsSupervisor || scope.CanCreateSignupShifts),
				CanCreateStaticShift = ClaimsAuthorizationHelper.CanCreateShift()
			});

			return View(model);
		}

		[HttpGet]
		public async Task<IActionResult> Day(int shiftDayId)
		{
			var day = shiftDayId > 0 ? await _shifts.GetShiftDayByIdAsync(shiftDayId) : null;
			var shift = day != null ? day.Shift ?? await _shifts.GetShiftByIdAsync(day.ShiftId) : null;
			if (day == null || shift == null || shift.DepartmentId != DepartmentId)
				return NotFound();

			if (shift.Groups == null)
				shift = await _shifts.GetShiftByIdAsync(shift.ShiftId) ?? shift;

			var scope = await ScopeAsync();
			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
				.Where(x => x != null).GroupBy(x => x.DepartmentGroupId).ToDictionary(x => x.Key, x => x.First().Name);

			var model = Element(new ShiftWorkspaceDayView
			{
				ShiftDayId = day.ShiftDayId,
				ShiftId = shift.ShiftId,
				ShiftName = shift.Name,
				Date = Iso(day.Day.Date),
				DateText = day.Day.ToString("D", CultureInfo.CurrentUICulture),
				BoardUrl = Url.Action(nameof(Board), "ShiftWorkspace", new { area = "User" }),
				CanEditShift = HasShiftClaim(ResgridClaimTypes.Actions.Update) && scope.CanManageShift(shift),
				CanSaveTemplate = scope.CanSuperviseShift(shift),
				Groups = (shift.Groups ?? new List<ShiftGroup>()).Where(x => x != null && scope.CanManageShiftGroup(shift, x.DepartmentGroupId))
					.Select(x => new ShiftWorkspaceOption { Id = x.DepartmentGroupId, Name = groups.TryGetValue(x.DepartmentGroupId, out var name) ? name : "" })
					.Where(x => !String.IsNullOrWhiteSpace(x.Name)).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
			});

			return View(model);
		}

		/// <summary>The one-page shift editor: new (shiftId empty) or an existing shift the caller manages.</summary>
		[HttpGet]
		public async Task<IActionResult> Editor(int? shiftId = null)
		{
			var scope = await ScopeAsync();
			Shift shift = null;

			if (shiftId > 0)
			{
				shift = await _shifts.GetShiftByIdAsync(shiftId.Value);
				if (shift == null || shift.DepartmentId != DepartmentId)
					return NotFound();

				if (!HasShiftClaim(ResgridClaimTypes.Actions.Update) || !scope.CanManageShift(shift))
					return Unauthorized();
			}
			else if (!ClaimsAuthorizationHelper.CanCreateShift() || !(scope.IsSupervisor || scope.CanCreateSignupShifts))
			{
				return Unauthorized();
			}

			var initial = await EditorInitialAsync(shift, scope);
			var model = Element(new ShiftWorkspaceEditorView
			{
				IsNew = shift == null,
				ShiftId = shift?.ShiftId ?? 0,
				ShiftName = shift?.Name,
				InitialJson = JsonConvert.SerializeObject(initial),
				ReturnUrl = Url.Action("Index", "Shifts", new { area = "User" }),
				CanSaveTemplate = shift != null && scope.CanSuperviseShift(shift)
			});

			return View(model);
		}

		/// <summary>Builds the editor's initial state (EditorInitial in ShiftEditorElement.tsx). Internal for tests.</summary>
		internal async Task<object> EditorInitialAsync(Shift shift, ShiftManagementScope scope)
		{
			var department = await DepartmentAsync();
			var today = await LocalTodayAsync();
			var nowUtc = DateTime.UtcNow;

			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).Where(x => x != null).ToList();
			var manageableGroups = groups.Where(x => scope.AllGroups || scope.CanManageGroup(x.DepartmentGroupId) || scope.SignupShiftsOnly).ToList();
			var roles = (await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>()).Where(x => x != null).ToList();
			var names = (await _departments.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
				.Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId))
				.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First().Name, StringComparer.OrdinalIgnoreCase);
			var memberGroup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (var group in groups)
				foreach (var member in group.Members ?? new List<DepartmentGroupMember>())
					if (member?.UserId != null && !memberGroup.ContainsKey(member.UserId))
						memberGroup[member.UserId] = group.DepartmentGroupId;

			var members = (await _departments.GetAllMembersForDepartmentAsync(DepartmentId) ?? new List<DepartmentMember>())
				.Where(x => x != null && !x.IsDeleted && x.IsDisabled != true && !x.IsImportDormant && !String.IsNullOrWhiteSpace(x.UserId)
				            && names.ContainsKey(x.UserId))
				.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase).Select(x => x.First())
				.Select(x => new { UserId = x.UserId, Name = names[x.UserId], GroupId = memberGroup.TryGetValue(x.UserId, out var g) ? g : 0 })
				.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			var units = (await _units.GetUnitsForDepartmentAsync(DepartmentId) ?? new List<Unit>()).Where(x => x != null)
				.Select(x => new { UnitId = x.UnitId, Name = x.Name, GroupId = x.StationGroupId ?? 0 }).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

			var rotationAccess = await SafeAsync(() => _rotations.GetAccessAsync(DepartmentId, UserId), null);
			var shiftGroupIds = (shift?.Groups ?? new List<ShiftGroup>()).Where(x => x != null).Select(x => x.DepartmentGroupId).ToList();
			var positionsEnabled = rotationAccess != null && rotationAccess.Enabled && (rotationAccess.IsDepartmentAdmin || rotationAccess.CanManage)
			                       && (shift == null || rotationAccess.CanManageShift(shiftGroupIds));

			var positions = new List<ShiftPosition>();
			if (shift != null && positionsEnabled)
				positions = (await SafeAsync(() => _positions.GetPositionsAsync(DepartmentId, shift.ShiftId), new List<ShiftPosition>()) ?? new List<ShiftPosition>())
					.Where(x => x != null && !x.IsDeleted).OrderBy(x => x.SortOrder).ThenBy(x => x.Name).ToList();

			var times = shift != null ? ShiftTimes.Resolve(shift) : default;
			var days = (shift?.Days ?? new List<ShiftDay>()).Where(x => x != null).OrderBy(x => x.Day).ToList();
			var personnel = shift != null && department != null
				? StandingRoster.Current(shift.Personnel, department)
				: new List<ShiftPerson>();

			return new
			{
				ShiftId = shift?.ShiftId ?? 0,
				Name = shift?.Name ?? "",
				Code = shift?.Code,
				Color = shift?.Color,
				AssignmentType = shift?.AssignmentType ?? (scope.SignupShiftsOnly ? (int)ShiftAssignmentTypes.Signup : (int)ShiftAssignmentTypes.Assigned),
				RequireApproval = shift?.RequireApproval == true,
				StartMinuteOfDay = shift != null ? (int?)times.StartMinute : null,
				DurationMinutes = shift != null ? (int?)times.DurationMinutes : null,
				SignupOnly = scope.SignupShiftsOnly,
				Groups = (shift?.Groups ?? new List<ShiftGroup>()).Where(x => x != null).Select(x => new
				{
					GroupId = x.DepartmentGroupId,
					Roles = (x.Roles ?? new List<ShiftGroupRole>()).Where(r => r != null).Select(r => new { RoleId = r.PersonnelRoleId, Required = r.Required }).ToList()
				}).ToList(),
				Personnel = (personnel ?? new List<ShiftPerson>()).Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId))
					.GroupBy(x => new { UserId = x.UserId.ToUpperInvariant(), GroupId = x.GroupId ?? 0 })
					.Select(x => new { UserId = x.First().UserId, GroupId = x.Key.GroupId }).ToList(),
				Days = days.Select(x => Iso(x.Day.Date)).Distinct().ToList(),
				LockedDays = days.Where(x => x.StartsOnUtc.HasValue ? x.StartsOnUtc.Value <= nowUtc : x.Day.Date < today)
					.Select(x => Iso(x.Day.Date)).Distinct().ToList(),
				Positions = positions.Select(x => new
				{
					x.ShiftPositionId,
					x.DepartmentGroupId,
					x.Name,
					x.RequiredRoleId,
					x.UnitId,
					x.MinimumCount,
					x.IsRequired,
					x.QualificationMode,
					x.ActiveFromMinute,
					x.ActiveToMinute,
					x.SortOrder
				}).ToList(),
				PositionsEnabled = positionsEnabled,
				Today = Iso(today),
				TimeZone = department?.TimeZone,
				Lookups = new
				{
					Groups = manageableGroups.Select(x => new { GroupId = x.DepartmentGroupId, x.Name }).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
					Roles = roles.Select(x => new { RoleId = x.PersonnelRoleId, x.Name }).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
					Members = members,
					Units = units
				},
				DetailsUrl = Url.Action(nameof(Board), "ShiftWorkspace", new { area = "User" })
			};
		}

		/// <summary>Static shifts (Workshifts) with their units, and who crews them this week (SF-26).</summary>
		[HttpGet]
		public async Task<IActionResult> Crews(string date = null)
		{
			var department = await DepartmentAsync();
			var workshifts = (await _workshifts.GetAllWorkshiftsByDepartmentAsync(DepartmentId) ?? new List<Workshift>())
				.Where(x => x != null && x.DeletedOn == null && x.DepartmentId == DepartmentId)
				.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			var unitNames = (await _units.GetUnitsForDepartmentAsync(DepartmentId) ?? new List<Unit>()).Where(x => x != null)
				.GroupBy(x => x.UnitId).ToDictionary(x => x.Key.ToString(CultureInfo.InvariantCulture), x => x.First().Name);

			var rows = new List<ShiftWorkspaceCrewRow>();
			var reads = 0;
			foreach (var workshift in workshifts)
			{
				var entities = workshift.Entities;
				if (entities == null && reads++ < MaxCrewUnitReads)
					entities = (await SafeAsync(() => _workshifts.GetWorkshiftByIdAsync(workshift.WorkshiftId), null))?.Entities;

				var start = department != null ? workshift.Start.TimeConverter(department) : workshift.Start;
				var end = department != null ? workshift.End.TimeConverter(department) : workshift.End;
				rows.Add(new ShiftWorkspaceCrewRow
				{
					WorkshiftId = workshift.WorkshiftId,
					Name = workshift.Name,
					Color = workshift.Color,
					Times = $"{start.ToString("t", CultureInfo.CurrentCulture)} – {end.ToString("t", CultureInfo.CurrentCulture)}",
					Units = String.Join(", ", (entities ?? new List<WorkshiftEntity>()).Where(x => x?.BackingId != null && unitNames.ContainsKey(x.BackingId))
						.Select(x => unitNames[x.BackingId]).Distinct().OrderBy(x => x, StringComparer.CurrentCultureIgnoreCase))
				});
			}

			var model = Element(new ShiftWorkspaceCrewsView
			{
				Date = TryParseDate(date, out var parsed) ? Iso(parsed) : "",
				CanCreate = ClaimsAuthorizationHelper.CanCreateShift(),
				CanEdit = HasShiftClaim(ResgridClaimTypes.Actions.Update),
				CanDelete = HasShiftClaim(ResgridClaimTypes.Actions.Delete),
				EditUrl = Url.Action("Edit", "Workshifts", new { area = "User" }),
				DayUrl = Url.Action("ViewDay", "Workshifts", new { area = "User" }),
				Workshifts = rows
			});

			return View(model);
		}

		// ---------------------------------------------------------------- templates

		[HttpGet]
		public async Task<IActionResult> Templates()
		{
			if (!(await ScopeAsync()).IsSupervisor)
				return Unauthorized();

			var model = await TemplatesModelAsync();
			model.Message = TempData["ShiftWorkspaceMessage"] as string;
			model.Error = TempData["ShiftWorkspaceError"] as string;
			return View(model);
		}

		/// <summary>Opens the apply form for a template (GET keeps the link shareable), with the first day today.</summary>
		[HttpGet]
		public async Task<IActionResult> ApplyTemplate(int id, int? shiftId = null)
		{
			if (!(await ScopeAsync()).IsSupervisor)
				return Unauthorized();

			var model = await TemplatesModelAsync();
			var template = model.Templates.FirstOrDefault(x => x.ShiftTemplateId == id && x.Kind == (int)ShiftTemplateKinds.DayRoster);
			if (template == null)
				return NotFound();

			model.ApplyTemplate = template;
			model.Apply = new ShiftWorkspaceTemplateApplyInput
			{
				ShiftTemplateId = id,
				ShiftId = shiftId ?? template.ShiftId ?? 0,
				Start = model.Today,
				Days = 1
			};
			return View(nameof(Templates), model);
		}

		/// <summary>Preview (confirm false) or apply (confirm true) a day-roster template over a range of days.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> ApplyTemplate(ShiftWorkspaceTemplateApplyInput input, bool confirm, CancellationToken cancellationToken)
		{
			if (!(await ScopeAsync()).IsSupervisor)
				return Unauthorized();

			var model = await TemplatesModelAsync();
			var template = input != null ? model.Templates.FirstOrDefault(x => x.ShiftTemplateId == input.ShiftTemplateId && x.Kind == (int)ShiftTemplateKinds.DayRoster) : null;
			if (template == null)
				return NotFound();

			model.ApplyTemplate = template;
			model.Apply = input;

			if (!TryParseDate(input.Start, out var start) || input.Days < 1 || input.Days > MaxTemplateDays || input.ShiftId <= 0
			    || !Enum.IsDefined(typeof(RosterChangeScopes), input.Scope) || !Enum.IsDefined(typeof(RosterApplyModes), input.Mode))
			{
				model.Error = String.Format(CultureInfo.CurrentCulture, L("Ws.Templates.Error"), RosterChangeReasons.InvalidRequest);
				return View(nameof(Templates), model);
			}

			var request = new RosterTemplateApplyRequest
			{
				ShiftTemplateId = template.ShiftTemplateId,
				ShiftId = input.ShiftId,
				Dates = Enumerable.Range(0, input.Days).Select(x => start.AddDays(x)).ToList(),
				Scope = (RosterChangeScopes)input.Scope,
				Mode = (RosterApplyModes)input.Mode,
				LaborRuleReason = String.IsNullOrWhiteSpace(input.LaborRuleReason) ? null : input.LaborRuleReason.Trim()
			};

			var actor = await ActorAsync();
			var outcome = confirm
				? await _rosterChanges.ApplyTemplateAsync(actor, request, cancellationToken)
				: await _rosterChanges.PreviewApplyTemplateAsync(actor, request, cancellationToken);
			outcome ??= RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest);

			if (confirm && outcome.Success && outcome.Applied)
			{
				var counts = outcome.Counts;
				TempData["ShiftWorkspaceMessage"] = String.Format(CultureInfo.CurrentCulture, L("Ws.Templates.Applied"), counts.Added, counts.Removed, counts.Moved);
				return RedirectToAction(nameof(Templates));
			}

			if (!outcome.Success)
				model.Error = String.Format(CultureInfo.CurrentCulture, L("Ws.Templates.Error"), outcome.Error);

			model.RequiresReason = outcome.RequiresReason;
			model.Preview = await ChangeRowsAsync(outcome.Items);
			return View(nameof(Templates), model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteTemplate(int id, CancellationToken cancellationToken)
		{
			if (!(await ScopeAsync()).IsSupervisor)
				return Unauthorized();

			var outcome = await _rosterChanges.DeleteTemplateAsync(await ActorAsync(), id, cancellationToken);
			if (outcome != null && outcome.Success)
				TempData["ShiftWorkspaceMessage"] = L("Ws.Templates.Deleted");
			else
				TempData["ShiftWorkspaceError"] = String.Format(CultureInfo.CurrentCulture, L("Ws.Templates.Error"), outcome?.Error ?? RosterChangeReasons.InvalidRequest);

			return RedirectToAction(nameof(Templates));
		}

		/// <summary>Saves a shift's definition (times, groups and needs, positions) as a template.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveShiftTemplate(int shiftId, string name, CancellationToken cancellationToken)
		{
			if (!(await ScopeAsync()).IsSupervisor)
				return Unauthorized();

			var outcome = await _rosterChanges.SaveDefinitionTemplateAsync(await ActorAsync(), shiftId, name, cancellationToken);
			Remember(outcome, L("Ws.Templates.Saved"));
			return RedirectToAction(nameof(Templates));
		}

		/// <summary>Saves who sits where on a day (optionally one group) as a template.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveDayTemplate(int shiftDayId, string name, int? groupId, CancellationToken cancellationToken)
		{
			if (!(await ScopeAsync()).IsSupervisor)
				return Unauthorized();

			var outcome = await _rosterChanges.SaveDayTemplateAsync(await ActorAsync(), shiftDayId, name, groupId > 0 ? groupId : null, cancellationToken);
			Remember(outcome, L("Ws.Templates.Saved"));
			return RedirectToAction(nameof(Templates));
		}

		/// <summary>A new shift from a definition template, no days yet; the editor opens on it to add days and people.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_Create)]
		public async Task<IActionResult> CreateShiftFromTemplate(int id, string name, CancellationToken cancellationToken)
		{
			if (!(await ScopeAsync()).IsSupervisor)
				return Unauthorized();

			var outcome = await _rosterChanges.CreateShiftFromTemplateAsync(await ActorAsync(), id, name, new List<DateTime>(), cancellationToken);
			if (outcome == null || !outcome.Success || !outcome.Id.HasValue)
			{
				Remember(outcome ?? RosterChangeOutcome.Fail(RosterChangeReasons.InvalidRequest), null);
				return RedirectToAction(nameof(Templates));
			}

			try
			{
				var saved = await _shifts.GetShiftByIdAsync(outcome.Id.Value);
				var number = await _settings.GetTextToCallNumberForDepartmentAsync(DepartmentId);
				_eventAggregator.SendMessage<ShiftCreatedEvent>(new ShiftCreatedEvent { DepartmentId = DepartmentId, DepartmentNumber = number, Item = saved });
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"ShiftId:{outcome.Id} created from a template: ShiftCreatedEvent");
			}

			return RedirectToAction(nameof(Editor), new { shiftId = outcome.Id.Value });
		}

		private void Remember(RosterChangeOutcome outcome, string success)
		{
			if (outcome != null && outcome.Success)
				TempData["ShiftWorkspaceMessage"] = success;
			else
				TempData["ShiftWorkspaceError"] = String.Format(CultureInfo.CurrentCulture, L("Ws.Templates.Error"), outcome?.Error ?? RosterChangeReasons.InvalidRequest);
		}

		private async Task<ShiftWorkspaceTemplatesView> TemplatesModelAsync()
		{
			var scope = await ScopeAsync();
			var department = await DepartmentAsync();
			var shifts = (await _shifts.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>()).Where(x => x != null).ToList();
			var shiftNames = shifts.GroupBy(x => x.ShiftId).ToDictionary(x => x.Key, x => x.First().Name);
			var groupNames = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).Where(x => x != null)
				.GroupBy(x => x.DepartmentGroupId).ToDictionary(x => x.Key, x => x.First().Name);
			var templates = await _rosterChanges.GetTemplatesAsync(DepartmentId) ?? new List<ShiftTemplate>();

			return new ShiftWorkspaceTemplatesView
			{
				CanSave = scope.IsSupervisor,
				CanCreateShift = ClaimsAuthorizationHelper.CanCreateShift(),
				Today = Iso(await LocalTodayAsync()),
				Shifts = shifts.Where(x => scope.CanSuperviseShift(x)).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
					.Select(x => new ShiftWorkspaceOption { Id = x.ShiftId, Name = x.Name }).ToList(),
				Templates = templates.Where(x => x != null && !x.IsDeleted).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).Select(x => new ShiftWorkspaceTemplateRow
				{
					ShiftTemplateId = x.ShiftTemplateId,
					Name = x.Name,
					Kind = x.Kind,
					KindText = x.Kind == (int)ShiftTemplateKinds.DayRoster ? L("Ws.Templates.KindDay") : L("Ws.Templates.KindDefinition"),
					ShiftId = x.ShiftId,
					ShiftName = x.ShiftId.HasValue && shiftNames.TryGetValue(x.ShiftId.Value, out var shiftName) ? shiftName : "",
					GroupName = x.DepartmentGroupId.HasValue && groupNames.TryGetValue(x.DepartmentGroupId.Value, out var groupName) ? groupName : "",
					EntryCount = x.Kind == (int)ShiftTemplateKinds.DayRoster
						? ShiftTemplatePayloads.ReadDayRoster(x).Entries.Count(e => e != null)
						: ShiftTemplatePayloads.ReadDefinition(x).Groups.Count(g => g != null),
					Updated = (department != null ? x.UpdatedOnUtc.TimeConverter(department) : x.UpdatedOnUtc).ToString("d", CultureInfo.CurrentCulture),
					CanManage = ShiftTemplatePayloads.CanManage(scope, x, UserId)
				}).ToList()
			};
		}

		private async Task<List<ShiftWorkspaceChangeRow>> ChangeRowsAsync(IEnumerable<RosterChangeItem> items)
		{
			var names = (await _departments.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
				.Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId))
				.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First().Name, StringComparer.OrdinalIgnoreCase);

			return (items ?? Enumerable.Empty<RosterChangeItem>()).Where(x => x != null).OrderBy(x => x.Date).ThenBy(x => x.UserId).Select(x => new ShiftWorkspaceChangeRow
			{
				Date = x.Date.ToString("d", CultureInfo.CurrentCulture),
				Member = x.UserId != null && names.TryGetValue(x.UserId, out var name) ? name : "",
				Change = L("Ws.Change." + x.Kind),
				State = L("Ws.State." + x.State),
				Reason = x.Reason
			}).ToList();
		}

		// ---------------------------------------------------------------- settings hub

		/// <summary>The module's configuration and personal settings pages, each card only for those who may open it.</summary>
		[HttpGet]
		public async Task<IActionResult> Settings()
		{
			var scope = await ScopeAsync();
			var isAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
			var rotationsOn = await SafeAsync(() => _rotations.IsEnabledAsync(DepartmentId), false);
			var labor = await SafeAsync(() => _laborRules.IsEnabledAsync(DepartmentId), false)
				? await SafeAsync(() => _laborRules.GetAccessAsync(DepartmentId, UserId), null)
				: null;

			return View(BuildSettings(new ShiftWorkspaceSettingsAccess
			{
				IsDepartmentAdmin = isAdmin,
				IsSupervisor = scope.IsSupervisor,
				Rotations = rotationsOn,
				LaborRules = labor != null && labor.IsMember && labor.CanViewOverrides
			}, L));
		}

		/// <summary>The hub's cards for <paramref name="access"/> (pure; unit tested).</summary>
		public static ShiftWorkspaceSettingsView BuildSettings(ShiftWorkspaceSettingsAccess access, Func<string, string> text)
		{
			access ??= new ShiftWorkspaceSettingsAccess();
			var view = new ShiftWorkspaceSettingsView();

			ShiftWorkspaceSettingsCard Card(string key, string icon, string controller, string action) => new ShiftWorkspaceSettingsCard
			{
				Id = "shift-settings-" + key.ToLowerInvariant(),
				Title = text("Ws.Tab." + key),
				Help = text("Ws.Settings." + key + "Help"),
				Icon = icon,
				Controller = controller,
				Action = action
			};

			var scheduling = new ShiftWorkspaceSettingsGroup { Title = text("Ws.Settings.Scheduling") };
			scheduling.Cards.Add(Card(ShiftWorkspaceTabKeys.Crews, "fa-truck", "ShiftWorkspace", "Crews"));
			if (access.IsSupervisor)
			{
				scheduling.Cards.Add(Card(ShiftWorkspaceTabKeys.Templates, "fa-clone", "ShiftWorkspace", "Templates"));
				scheduling.Cards.Add(Card(ShiftWorkspaceTabKeys.Staffing, "fa-users", "Shifts", "ShiftStaffing"));
			}
			if (access.Rotations)
				scheduling.Cards.Add(Card(ShiftWorkspaceTabKeys.Rotations, "fa-refresh", "ShiftRotations", "Index"));
			if (access.LaborRules)
				scheduling.Cards.Add(Card(ShiftWorkspaceTabKeys.LaborRules, "fa-balance-scale", "LaborRules", "Index"));
			view.Groups.Add(scheduling);

			if (access.IsDepartmentAdmin)
			{
				var department = new ShiftWorkspaceSettingsGroup { Title = text("Ws.Settings.Department") };
				department.Cards.Add(Card(ShiftWorkspaceTabKeys.Settings, "fa-sliders", "ShiftRosterSettings", "Index"));
				department.Cards.Add(Card(ShiftWorkspaceTabKeys.StaffingAutomation, "fa-magic", "ShiftStaffingAutomation", "Index"));
				department.Cards.Add(Card(ShiftWorkspaceTabKeys.Notifications, "fa-bullhorn", "ShiftNotifications", "Index"));
				view.Groups.Add(department);
			}

			var personal = new ShiftWorkspaceSettingsGroup { Title = text("Ws.Settings.Personal") };
			personal.Cards.Add(Card(ShiftWorkspaceTabKeys.MyNotifications, "fa-bell-o", "ShiftNotifications", "Mine"));
			personal.Cards.Add(Card(ShiftWorkspaceTabKeys.Sharing, "fa-share-alt", "ShiftSharing", "Index"));
			view.Groups.Add(personal);

			return view;
		}

		/// <summary>A sub-module that cannot answer (its flag table, its access read) hides its part of a page instead of failing the page.</summary>
		private static async Task<T> SafeAsync<T>(Func<Task<T>> read, T fallback)
		{
			try
			{
				return await read();
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts workspace: a sub-module read failed; its part of the page is hidden.");
				return fallback;
			}
		}
	}

	/// <summary>What the settings hub shows (read by <see cref="ShiftWorkspaceController.Settings"/>).</summary>
	public sealed class ShiftWorkspaceSettingsAccess
	{
		public bool IsDepartmentAdmin { get; set; }
		public bool IsSupervisor { get; set; }
		public bool Rotations { get; set; }
		public bool LaborRules { get; set; }
	}
}

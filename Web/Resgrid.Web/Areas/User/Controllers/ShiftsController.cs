using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models;
using Resgrid.Web.Areas.User.Models.Calendar;
using Resgrid.Web.Areas.User.Models.DispatcherDesk;
using Resgrid.Web.Areas.User.Models.LaborRules;
using Resgrid.Web.Areas.User.Models.Shifts;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	// Shifts SM2 direct replace: with Shifts.Workspace on, the classic GET pages that have a workspace page redirect to it.
	[TypeFilter(typeof(Resgrid.Web.Filters.ShiftsWorkspaceRedirectFilter))]
	public class ShiftsController : SecureBaseController
	{
		// The shift calendars load everything at once when they do not send a range.
		private const int CalendarDaysBack = 60;
		private const int CalendarDaysAhead = 180;
		private const int MaxCalendarRangeDays = 400;
		private const int MaxStaffingOverviewDays = 62;

		private const string MessageKey = "ShiftsMessage";
		private const string MessageTypeKey = "ShiftsMessageType";

		private static readonly string[] ShiftDateFormats = { "MM/dd/yyyy", "M/d/yyyy", "yyyy-MM-dd", "yyyy/MM/dd" };

		private readonly IShiftsService _shiftsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IDepartmentsService _departmentService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IEventAggregator _eventAggregator;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly Model.Services.IAuthorizationService _authorizationService;
		private readonly IWorkShiftsService _workshiftsService;
		private readonly IShiftStaffingService _shiftStaffingService;
		private readonly IUnitsService _unitsService;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Shifts.Shifts> _localizer;
		private readonly IShiftDispatchersService _shiftDispatchersService;
		private readonly IDispatchAccessService _dispatchAccessService;
		private readonly IDispatcherPresenceService _dispatcherPresenceService;
		private readonly IDispatcherDeskConfigService _dispatcherDeskConfigService;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.DispatcherDesk.DispatcherDesk> _deskLocalizer;
		private readonly ILaborRulesService _laborRulesService;
		private readonly ISignatureService _signatures;

		public ShiftsController(IShiftsService shiftsService, IDepartmentGroupsService departmentGroupsService, IDepartmentsService departmentService,
			IPersonnelRolesService personnelRolesService, IEventAggregator eventAggregator, IDepartmentSettingsService departmentSettingsService,
			Model.Services.IAuthorizationService authorizationService, IWorkShiftsService workshiftsService, IShiftStaffingService shiftStaffingService,
			IUnitsService unitsService, IStringLocalizer<Resgrid.Localization.Areas.User.Shifts.Shifts> localizer,
			IShiftDispatchersService shiftDispatchersService, IDispatchAccessService dispatchAccessService,
			IDispatcherPresenceService dispatcherPresenceService, IDispatcherDeskConfigService dispatcherDeskConfigService,
			IStringLocalizer<Resgrid.Localization.Areas.User.DispatcherDesk.DispatcherDesk> deskLocalizer, ILaborRulesService laborRulesService,
			ISignatureService signatures = null)
		{
			_laborRulesService = laborRulesService;
			_signatures = signatures;
			_shiftDispatchersService = shiftDispatchersService;
			_dispatchAccessService = dispatchAccessService;
			_dispatcherPresenceService = dispatcherPresenceService;
			_dispatcherDeskConfigService = dispatcherDeskConfigService;
			_deskLocalizer = deskLocalizer;
			_shiftStaffingService = shiftStaffingService;
			_unitsService = unitsService;
			_shiftsService = shiftsService;
			_departmentGroupsService = departmentGroupsService;
			_departmentService = departmentService;
			_personnelRolesService = personnelRolesService;
			_eventAggregator = eventAggregator;
			_departmentSettingsService = departmentSettingsService;
			_authorizationService = authorizationService;
			_workshiftsService = workshiftsService;
			_localizer = localizer;
		}

		#region Shift definitions

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> Index()
		{
			var model = new ShiftsIndexModel();
			model.Shifts = await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>();
			var indexDepartment = await _departmentService.GetDepartmentByIdAsync(DepartmentId, false);
			foreach (var listed in model.Shifts.Where(x => x != null))
				model.CurrentPersonnelCounts[listed.ShiftId] = Resgrid.Model.Roster.StandingRoster.Current(listed.Personnel, indexDepartment).Count;

			var scope = await GetScopeAsync();

			model.IsUserAdminOrGroupAdmin = scope.IsSupervisor;
			model.CanUpdateShifts = User.HasClaim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update);
			model.CanDeleteShifts = User.HasClaim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Delete);
			model.ManageableShiftIds = new HashSet<int>(model.Shifts.Where(x => x != null && scope.CanManageShift(x)).Select(x => x.ShiftId));

			var authority = await GetTradeAuthorityAsync(scope);
			model.HasApprovals = authority.HasApprovals;
			model.ShowDispatcherDeskSettings = ClaimsAuthorizationHelper.IsUserDepartmentAdmin();
			model.ShowStaffingAutomation = model.ShowDispatcherDeskSettings;
			// The Activity report's own rule (DispatcherDeskController.Activity): department admins and desk supervisors, an
			// on-duty desk supervisor without the Dispatch login included.
			model.ShowDispatcherActivity = model.ShowDispatcherDeskSettings || await _dispatcherPresenceService.CanSuperviseAsync(DepartmentId, UserId);
			// The board and the break planner's rule (DispatcherDeskController.DeskAccess.CanView), which admits desk supervisors too.
			model.ShowDispatcherDesk = model.ShowDispatcherActivity || scope.IsSupervisor ||
			                           await _dispatchAccessService.CanUseDispatchAsync(DepartmentId, UserId);

			if (authority.HasApprovals)
			{
				var pending = await GetPendingApprovalsAsync(scope, model.Shifts, authority);
				model.PendingApprovalsCount = pending.Signups.Count + pending.Trades.Count;
			}

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_Create)]
		public async Task<IActionResult> NewShift()
		{
			var model = new NewShiftView();
			model.Shift = new Shift();

			await SetNewShiftScopeAsync(model, await GetScopeAsync());
			if (model.SignupShiftsOnly)
				model.AssignmentType = ShiftAssignmentTypes.Signup;
			ViewBag.ShiftAssignmentTypes = AssignmentTypeChoices(model);
			model.Dispatch = await BuildDispatchSectionAsync(null, null, true, null);
			(model.ShowStaffingAutomation, model.StaffingAutomationCovered) = await GetStaffingAutomationChoiceAsync(0);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_Create)]
		public async Task<IActionResult> NewShift(NewShiftView model, IFormCollection form, CancellationToken cancellationToken)
		{
			if (model == null)
				return RedirectToAction("NewShift");

			model.Shift = model.Shift ?? new Shift();

			// A new shift is always a new row with new children: posted ids would make the save update other rows by key.
			// The form never posts the child collections; groups, days and personnel are rebuilt from their own fields below.
			model.Shift.ShiftId = 0;
			model.Shift.Groups = null;
			model.Shift.Days = null;
			model.Shift.Personnel = null;
			model.Shift.Admins = null;
			model.Shift.Signups = null;

			model.Shift.AssignmentType = (int)model.AssignmentType;
			model.Shift.DepartmentId = DepartmentId;
			model.Shift.ScheduleType = (int)ShiftScheduleTypes.Manual;
			model.Shift.Name = form["Shift_Name"];
			model.Shift.Code = form["Shift_Code"];
			model.Shift.StartTime = form["Shift_StartTime"];
			model.Shift.EndTime = form["Shift_EndTime"];
			model.Shift.RequireApproval = model.RequireApproval;

			// SM1 time model: a start minute and a length, validated on the server (SF-16).
			var timeError = Resgrid.Model.Roster.ShiftTimes.TryNormalize(model.Shift.StartTime, model.Shift.EndTime, LengthMinutes(model.LengthHours),
				out var newStartMinute, out var newDuration);
			if (timeError != Resgrid.Model.Roster.ShiftTimeErrors.None)
				ModelState.AddModelError("", ShiftTimeErrorText(timeError));
			else
				Resgrid.Model.Roster.ShiftTimes.Apply(model.Shift, newStartMinute, newDuration,
					(await _departmentService.GetDepartmentByIdAsync(DepartmentId, false))?.Use24HourTime ?? false);

			var scope = await GetScopeAsync();
			await SetNewShiftScopeAsync(model, scope);
			ViewBag.ShiftAssignmentTypes = AssignmentTypeChoices(model);

			var groups = ReadShiftGroups(form, null);
			var personnel = model.AssignmentType == ShiftAssignmentTypes.Assigned ? ReadPersonnel(form) : new List<ShiftPerson>();

			if (scope.SignupShiftsOnly)
			{
				// D21 (SF-12): Create Shift set to "Everyone" lets a member create sign-up shifts, for any of the department's groups, and
				// nothing else. They do not supervise the shift afterwards.
				var departmentGroupIds = new HashSet<int>((model.Groups ?? new List<DepartmentGroup>()).Where(x => x != null).Select(x => x.DepartmentGroupId));
				if (model.AssignmentType != ShiftAssignmentTypes.Signup)
					ModelState.AddModelError("", _localizer["ShiftCreateSignupOnly"]);
				else if (groups.Any(x => !departmentGroupIds.Contains(x.DepartmentGroupId)))
					ModelState.AddModelError("", _localizer["ShiftGroupsOutsideScope"]);
			}
			// A group-scoped supervisor (a contracted provider) builds shifts for their own groups only, and needs at least
			// one of them on the shift to be able to manage it afterwards.
			else if (!scope.AllGroups)
			{
				if (!groups.Any() || groups.Any(x => !scope.GroupIds.Contains(x.DepartmentGroupId)) ||
				    personnel.Any(x => x.GroupId.HasValue && !scope.GroupIds.Contains(x.GroupId.Value)))
					ModelState.AddModelError("", _localizer["ShiftGroupsOutsideScope"]);
			}

			if (ModelState.IsValid)
			{
				if (groups.Any())
					model.Shift.Groups = new Collection<ShiftGroup>(groups);

				if (!String.IsNullOrWhiteSpace(model.Dates))
				{
					model.Shift.Days = new Collection<ShiftDay>();
					var dates = model.Dates.Split(char.Parse(","));

					foreach (var date in dates)
					{
						var shiftDate = DateTimeHelpers.ConvertKendoCalDate(date);

						if (model.Shift.Days.Count == 0)
							model.Shift.StartDay = shiftDate;

						model.Shift.Days.Add(new ShiftDay { Day = shiftDate });
					}
				}
				else
				{
					model.Shift.StartDay = DateTime.UtcNow.TimeConverter(await _departmentService.GetDepartmentByIdAsync(DepartmentId, false));
				}

				if (model.AssignmentType == ShiftAssignmentTypes.Assigned)
					model.Shift.Personnel = new Collection<ShiftPerson>(personnel);

				var newShift = await _shiftsService.SaveShiftAsync(model.Shift, cancellationToken);

				if (newShift != null)
				{
					await SaveDispatchSectionAsync(newShift, model.Dispatch, form, cancellationToken);
					await SaveStaffingAutomationChoiceAsync(newShift.ShiftId, model.ShowStaffingAutomation, model.StaffingAutomationCovered, cancellationToken);

					// Only a saved shift is announced: the outbound handler reads the shift id from the event's item.
					var number = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(DepartmentId);
					_eventAggregator.SendMessage<ShiftCreatedEvent>(new ShiftCreatedEvent() { DepartmentId = DepartmentId, DepartmentNumber = number, Item = newShift });
				}

				return RedirectToAction("Index");
			}

			model.Dispatch = await BuildDispatchSectionAsync(null, model.Dispatch, true, form);
			model.ShowStaffingAutomation = (await GetStaffingAutomationChoiceAsync(0)).Show;

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<IActionResult> EditShiftDetails(int shiftId)
		{
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);

			if (shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			var scope = await GetScopeAsync();

			if (!scope.CanManageShift(shift))
				return Unauthorized();

			var model = new EditShiftView();
			model.Shift = await _shiftsService.PopulateShiftData(shift, true, true, true, false, false);
			model.AssignmentType = (ShiftAssignmentTypes)shift.AssignmentType;
			model.RequireApproval = shift.RequireApproval == true;
			model.LengthHours = LengthHoursForEditor(shift);
			await SetEditShiftScopeAsync(model, scope);
			model.Dispatch = await BuildDispatchSectionAsync(shift, null, shift.AssignmentType == (int)ShiftAssignmentTypes.Assigned, null);
			(model.ShowStaffingAutomation, model.StaffingAutomationCovered) = await GetStaffingAutomationChoiceAsync(shift.ShiftId);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<IActionResult> EditShiftDetails(EditShiftView model, IFormCollection form, CancellationToken cancellationToken)
		{
			if (model?.Shift == null)
				return RedirectToAction("Index");

			var shift = await _shiftsService.GetShiftByIdAsync(model.Shift.ShiftId);

			if (shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			var scope = await GetScopeAsync();

			if (!scope.CanManageShift(shift))
				return Unauthorized();

			// SM1 time model: validated on the server (SF-16); a change goes through ChangeShiftTimesAsync, which keeps started days as they ran
			// unless the editor chose otherwise (SF-18).
			var (oldStartMinute, oldDuration) = Resgrid.Model.Roster.ShiftTimes.Resolve(shift);
			var editTimeError = Resgrid.Model.Roster.ShiftTimes.TryNormalize(model.Shift.StartTime, model.Shift.EndTime, LengthMinutes(model.LengthHours),
				out var startMinute, out var duration);
			if (editTimeError != Resgrid.Model.Roster.ShiftTimeErrors.None)
				ModelState.AddModelError("", ShiftTimeErrorText(editTimeError));

			if (ModelState.IsValid)
			{
				// SF-19: members hear about a change only when something changed (a save with nothing changed raises no ShiftUpdatedEvent).
				var detailsChanged = !String.Equals(shift.Name ?? "", model.Shift.Name ?? "", StringComparison.Ordinal) ||
				                     !String.Equals(shift.Code ?? "", model.Shift.Code ?? "", StringComparison.Ordinal) ||
				                     !String.Equals(shift.Color ?? "", model.Shift.Color ?? "", StringComparison.OrdinalIgnoreCase) ||
				                     (shift.RequireApproval == true) != model.RequireApproval;
				var timesChanged = startMinute != oldStartMinute || duration != oldDuration;
				var personnelChanged = false;
				var personnelRefused = false;

				shift.Name = model.Shift.Name;
				shift.Code = model.Shift.Code;
				shift.Color = model.Shift.Color;
				shift.RequireApproval = model.RequireApproval;

				// Only the shift row: days, groups, personnel and signups have their own screens, and a cascading save of
				// this loaded instance would re-sync them.
				await _shiftsService.UpdateShiftAsync(shift, cancellationToken);

				if (timesChanged)
				{
					await _shiftsService.ChangeShiftTimesAsync(shift.ShiftId, startMinute, duration, model.ApplyTimesToPastDays, cancellationToken);
					// The service saved the new times on its own copy: reload so the update event and the steps below see them.
					shift = await _shiftsService.GetShiftByIdAsync(shift.ShiftId) ?? shift;
					_eventAggregator.SendMessage<AuditEvent>(new AuditEvent
					{
						DepartmentId = DepartmentId,
						UserId = UserId,
						Type = AuditLogTypes.ShiftTimesChanged,
						Before = Newtonsoft.Json.JsonConvert.SerializeObject(new { shift.ShiftId, StartMinuteOfDay = oldStartMinute, DurationMinutes = oldDuration }),
						After = Newtonsoft.Json.JsonConvert.SerializeObject(new
						{
							shift.ShiftId, StartMinuteOfDay = startMinute, DurationMinutes = duration, model.ApplyTimesToPastDays
						}),
						Successful = true
					});
				}

				// The assignment type comes from the database (the form never posts it). Only an Assigned shift has a
				// standing roster, and only once the page has loaded it into the pickers: saving before they finished
				// loading would otherwise take everyone off the shift.
				var assigned = shift.AssignmentType == (int)ShiftAssignmentTypes.Assigned;
				var loaded = String.Equals(form["PersonnelLoaded"], "true", StringComparison.OrdinalIgnoreCase);
				if (assigned && loaded)
				{
					var personnel = ReadPersonnel(form);
					// SM2 VS9: the pickers show (and the save diffs against) the standing roster in effect today; ended and future rows stay.
					var standingToday = Resgrid.Model.Roster.StandingRoster.Current(shift.Personnel, await _departmentService.GetDepartmentByIdAsync(DepartmentId, false));

					if (!scope.AllGroups)
					{
						// A group-scoped supervisor only gets pickers for their own groups; people placed in any other group
						// stay where they are (as of today: SM2 VS9 standing rows are effective-dated).
						personnel.RemoveAll(x => x.GroupId.HasValue && !scope.GroupIds.Contains(x.GroupId.Value));

						foreach (var kept in standingToday.Where(x => x != null && x.GroupId.HasValue && !scope.GroupIds.Contains(x.GroupId.Value)))
						{
							if (!personnel.Any(x => SameUser(x.UserId, kept.UserId) && x.GroupId == kept.GroupId))
								personnel.Add(new ShiftPerson { UserId = kept.UserId, GroupId = kept.GroupId });
						}
					}

					personnelChanged = !SamePersonnel(standingToday, personnel);
					personnelRefused = !await _shiftsService.UpdateShiftPersonnel(shift, personnel, scope, cancellationToken);
				}

				if (!personnelRefused)
				{
					await SaveDispatchSectionAsync(shift, model.Dispatch, form, cancellationToken);
					if (assigned && !loaded)
					{
						var previous = TempData[MessageKey] as string;
						var warning = _localizer["PersonnelNotSaved"].Value;
						SetMessage(String.IsNullOrWhiteSpace(previous) ? warning : previous + " " + warning,
							TempData[MessageTypeKey] as string == "danger" ? "danger" : "warning");
					}
					await SaveStaffingAutomationChoiceAsync(shift.ShiftId, model.ShowStaffingAutomation, model.StaffingAutomationCovered, cancellationToken);
				}

				if (detailsChanged || timesChanged || (personnelChanged && !personnelRefused))
				{
					var number = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(DepartmentId);
					_eventAggregator.SendMessage<ShiftUpdatedEvent>(new ShiftUpdatedEvent() { DepartmentId = DepartmentId, DepartmentNumber = number, Item = shift });
				}

				if (personnelRefused)
				{
					if (!detailsChanged && !timesChanged)
						return Forbid();

					SetMessage(_localizer["ShiftPersonnelRefusedAfterSave"].Value, "warning");
				}

				return RedirectToAction("Index");
			}

			model.Shift = await _shiftsService.PopulateShiftData(shift, true, true, true, false, false);
			model.AssignmentType = (ShiftAssignmentTypes)shift.AssignmentType;
			await SetEditShiftScopeAsync(model, scope);
			model.Dispatch = await BuildDispatchSectionAsync(shift, model.Dispatch, shift.AssignmentType == (int)ShiftAssignmentTypes.Assigned, form);
			model.ShowStaffingAutomation = (await GetStaffingAutomationChoiceAsync(shift.ShiftId)).Show;

			return View(model);
		}

		/// <summary>
		/// Shifts SM2 direct replace: the shift settings the workspace editor (ShiftWorkspace/Editor) does not hold, on the workspace shell:
		/// dispatchers on duty (M0324, with the break plan) and the staffing automation choice. The same model, checks and saves as
		/// <see cref="EditShiftDetails(int)"/>; the editor links here.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<IActionResult> ShiftOptions(int shiftId, bool saved = false)
		{
			var shift = shiftId > 0 ? await _shiftsService.GetShiftByIdAsync(shiftId) : null;

			if (shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			var scope = await GetScopeAsync();

			if (!scope.CanManageShift(shift))
				return Unauthorized();

			var model = new EditShiftView();
			model.Shift = await _shiftsService.PopulateShiftData(shift, true, true, true, false, false);
			model.AssignmentType = (ShiftAssignmentTypes)shift.AssignmentType;
			model.Dispatch = await BuildDispatchSectionAsync(shift, null, shift.AssignmentType == (int)ShiftAssignmentTypes.Assigned, null);
			(model.ShowStaffingAutomation, model.StaffingAutomationCovered) = await GetStaffingAutomationChoiceAsync(shift.ShiftId);
			ViewData["ShiftOptionsSaved"] = saved;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<IActionResult> ShiftOptions(EditShiftView model, IFormCollection form, CancellationToken cancellationToken)
		{
			var shiftId = model?.Shift?.ShiftId ?? 0;
			var shift = shiftId > 0 ? await _shiftsService.GetShiftByIdAsync(shiftId) : null;

			if (shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			var scope = await GetScopeAsync();

			if (!scope.CanManageShift(shift))
				return Unauthorized();

			await SaveDispatchSectionAsync(shift, model.Dispatch, form, cancellationToken);
			await SaveStaffingAutomationChoiceAsync(shift.ShiftId, model.ShowStaffingAutomation, model.StaffingAutomationCovered, cancellationToken);

			return RedirectToAction("ShiftOptions", new { shiftId = shift.ShiftId, saved = true });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<IActionResult> EditShiftDays(int shiftId)
		{
			var model = new EditShiftView();

			// A missing or bogus shiftId binds to 0 and GetShiftByIdAsync returns null for it.
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);

			if (shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!(await GetScopeAsync()).CanManageShift(shift))
				return Unauthorized();

			model.Shift = shift;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<IActionResult> EditShiftDays(EditShiftView model, CancellationToken cancellationToken)
		{
			if (model?.Shift == null)
				return RedirectToAction("Index");

			var shift = await _shiftsService.GetShiftByIdAsync(model.Shift.ShiftId);

			if (shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!(await GetScopeAsync()).CanManageShift(shift))
				return Unauthorized();

			var days = new List<ShiftDay>();
			DateTime? startDay = null;

			if (!String.IsNullOrWhiteSpace(model.Dates))
			{
				var dates = model.Dates.Split(char.Parse(","));

				// A shift that has no days yet comes back from the JSON projection with Days null
				// rather than an empty collection, and that is exactly the case this branch is for.
				var hasExistingDays = shift.Days != null && shift.Days.Count > 0;

				for (int i = 0; i < dates.Length; i++)
				{
					var date = DateTimeHelpers.ConvertKendoCalDate(dates[i]);

					// First posted date wins, matching how NewShift seeds StartDay on creation.
					if (!hasExistingDays && i == 0)
						startDay = date;

					days.Add(new ShiftDay { Day = date });
				}
			}
			else
			{
				startDay = DateTime.UtcNow.TimeConverter(await _departmentService.GetDepartmentByIdAsync(DepartmentId, false));
			}

			// SF-03 guard (D44): started or processed days are never removed here (the picker leaves them out), removing every
			// upcoming day needs the page's confirmation, so an empty or still-loading picker cannot wipe the schedule, and an upcoming
			// day the page never showed (added by someone else since it loaded) is never removed: the save is refused instead.
			var loadedDates = String.IsNullOrWhiteSpace(model.LoadedDates)
				? new List<DateTime>()
				: model.LoadedDates.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => DateTimeHelpers.ConvertKendoCalDate(x.Trim())).ToList();
			var department = await _departmentService.GetDepartmentByIdAsync(DepartmentId, false);
			var guard = ShiftDayEditGuard.Plan(shift, shift.Days, days, DateTime.UtcNow.TimeConverter(department), model.ConfirmRemoveAll, loadedDates);

			if (guard.ChangedSinceLoaded)
			{
				ModelState.AddModelError(nameof(model.Dates), _localizer["ShiftDaysChangedSinceLoaded"]);
				model.Shift = shift;
				model.ConfirmRemoveAll = false;
				return View(model);
			}

			if (guard.NeedsConfirmation)
			{
				ModelState.AddModelError(nameof(model.Dates), _localizer["ShiftDaysRemoveAllConfirmRequired"]);
				model.Shift = shift;
				model.ConfirmRemoveAll = false;
				return View(model);
			}

			days = guard.Days;
			// SF-19: a save that adds or removes no date tells nobody.
			var datesChanged = !new HashSet<DateTime>((shift.Days ?? new List<ShiftDay>()).Where(x => x != null).Select(x => x.Day.Date))
				.SetEquals(days.Where(x => x != null).Select(x => x.Day.Date));
			await _shiftsService.UpdateShiftDatesAsync(shift, days, cancellationToken);

			if (guard.KeptCount > 0)
				SetMessage(String.Format(_localizer["ShiftDaysStartedKept"].Value, guard.KeptCount), "info");

			// StartDay used to be assigned to the posted model, which is never saved, so it never
			// reached the database. Write it to the loaded shift once the days are in.
			if (startDay.HasValue && shift.StartDay != startDay.Value)
				await _shiftsService.UpdateShiftStartDayAsync(shift, startDay.Value, cancellationToken);

			if (datesChanged)
			{
				var number = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(DepartmentId);
				_eventAggregator.SendMessage<ShiftDaysAddedEvent>(new ShiftDaysAddedEvent() { DepartmentId = DepartmentId, DepartmentNumber = number, Item = shift });
			}

			return RedirectToAction("Index");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<IActionResult> EditShiftGroups(int shiftId)
		{
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);

			if (shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			var scope = await GetScopeAsync();

			if (!scope.CanManageShift(shift))
				return Unauthorized();

			var model = new EditShiftView();
			model.Shift = await _shiftsService.PopulateShiftData(shift, true, true, true, false, false);
			SetScope(model, scope);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<IActionResult> EditShiftGroups(EditShiftView model, IFormCollection form, CancellationToken cancellationToken)
		{
			if (model?.Shift == null)
				return RedirectToAction("Index");

			var shift = await _shiftsService.GetShiftByIdAsync(model.Shift.ShiftId);

			if (shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			var scope = await GetScopeAsync();

			if (!scope.CanManageShift(shift))
				return Unauthorized();

			model.Shift = shift;
			SetScope(model, scope);

			if (ModelState.IsValid)
			{
				// The loaded shift's own groups: existing rows keep their ids.
				var groups = ReadShiftGroups(form, shift.Groups);

				if (!scope.AllGroups && (!groups.Any() || groups.Any(x => !scope.GroupIds.Contains(x.DepartmentGroupId))))
				{
					ModelState.AddModelError("", _localizer["ShiftGroupsOutsideScope"]);
					return View(model);
				}

				await _shiftsService.UpdateShiftGroupsAsync(shift, groups, cancellationToken);

				return RedirectToAction("Index");
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_Delete)]
		public async Task<IActionResult> DeleteShift(int shiftId, CancellationToken cancellationToken)
		{
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);

			if (shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!(await GetScopeAsync()).CanManageShift(shift))
				return Unauthorized();

			await _shiftsService.DeleteShift(shift, cancellationToken);
			SetMessage(_localizer["ShiftDeleted"]);

			return RedirectToAction("Index");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> ShiftCalendar(int shiftId)
		{
			var model = new ShiftCalendarView();
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);

			if (shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			model.Shift = shift;

			return View(model);
		}

		#endregion Shift definitions

		#region Shift day

		/// <summary>
		/// The old sign-up page. Every shift day now has one page (<see cref="ViewShift"/>) with the roster, needs,
		/// sign-up buttons and supervisor tools, so this only forwards to it.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public IActionResult Signup(int shiftDayId)
		{
			return RedirectToAction("ViewShift", new { shiftDayId });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> ViewShift(int shiftDayId)
		{
			ShiftDaySchedule schedule;
			try
			{
				// SM1: the day with certification gaps and overlaps on its roster rows (warn only).
				schedule = await _shiftsService.GetShiftDayScheduleWithChecksAsync(shiftDayId);
			}
			catch (Resgrid.Model.Roster.RosterUnavailableException)
			{
				// A failed read is an error, never an empty roster (SF-13).
				SetMessage(_localizer["RosterUnavailable"], "danger");
				return RedirectToAction("Index");
			}

			if (schedule?.Shift == null || schedule.Day == null)
				return RedirectToAction("Index");

			if (schedule.Shift.DepartmentId != DepartmentId)
				return Unauthorized();

			var lookups = await GetLookupsAsync();
			var model = await BuildShiftDayViewAsync(schedule, lookups);
			model.Dispatch = await BuildDayDispatchAsync(schedule, lookups, model);

			return View(model);
		}

		/// <summary>
		/// Shifts SM2 direct replace: the classic day page's panels the workspace day page (ShiftWorkspace/Day) does not draw itself
		/// (your status and sign-up, pending sign-ups to review, trades, day dispatchers, the day's tool links), as a fragment the day
		/// page loads. The same model as <see cref="ViewShift"/>, and the same POST endpoints (they return to ViewShift, which opens the
		/// workspace day while the flag is on). 404 when the day is gone or in another department; 503 when the roster cannot be read.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> DayPanels(int shiftDayId)
		{
			ShiftDaySchedule schedule;
			try
			{
				schedule = await _shiftsService.GetShiftDayScheduleWithChecksAsync(shiftDayId);
			}
			catch (Resgrid.Model.Roster.RosterUnavailableException)
			{
				return StatusCode(503);
			}

			if (schedule?.Shift == null || schedule.Day == null || schedule.Shift.DepartmentId != DepartmentId)
				return NotFound();

			var lookups = await GetLookupsAsync();
			var model = await BuildShiftDayViewAsync(schedule, lookups);
			model.Dispatch = await BuildDayDispatchAsync(schedule, lookups, model);

			return PartialView("_DayPanels", model);
		}

		/// <summary>Signing up changes state, so it is a POST; an old link to it just lands on the day.</summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public IActionResult ShiftDaySignup(int shiftDayId)
		{
			return RedirectToAction("ViewShift", new { shiftDayId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> ShiftDaySignup(int shiftDayId, int? groupId, CancellationToken cancellationToken)
		{
			var (day, shift) = await GetShiftDayWithShiftAsync(shiftDayId);

			if (day == null || shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			// Labor rules (Shifts SM4): Warn/Info go ahead and show; RequireReason waits for a reason; Block stops (no self-override).
			var result = await _shiftsService.SignupUserForShiftDayAsync(shiftDayId, groupId > 0 ? groupId : null, UserId, cancellationToken, LaborRuleReason());
			var laborGate = result.LaborGate ?? LaborRuleGate.Open;
			if (!laborGate.Proceeds)
				return await LaborRuleConfirmAsync(laborGate, "ShiftDaySignup", Url.Action("ViewShift", new { shiftDayId }),
					("shiftDayId", shiftDayId.ToString(CultureInfo.InvariantCulture)), ("groupId", groupId?.ToString(CultureInfo.InvariantCulture)));

			if (!result.Success)
			{
				SetError(result.Error);
				return RedirectToAction("ViewShift", new { shiftDayId });
			}

			await LaborRuleCompleteAsync(laborGate, cancellationToken, result.RecordedOverrides);

			return RedirectToAction("SignupSuccess", new { shiftSignupId = result.Item.ShiftSignupId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> DeleteShiftDaySignup(int shiftSignupId, int shiftDayId, CancellationToken cancellationToken)
		{
			var (signup, denied) = await GetDeletableSignupAsync(shiftSignupId);

			if (denied != null)
				return denied;

			if (signup != null)
				await DeleteSignupUnlessTradedAsync(signup, cancellationToken);

			return RedirectToAction("ViewShift", new { shiftDayId });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> SignupSuccess(int shiftSignupId)
		{
			var model = new ShiftSignupView();
			model.Signup = await _shiftsService.GetShiftSignupByIdAsync(shiftSignupId);

			if (model.Signup == null || !SameUser(model.Signup.UserId, UserId))
				return RedirectToAction("YourShifts");

			model.Signup.Shift = await _shiftsService.GetShiftByIdAsync(model.Signup.ShiftId);

			if (model.Signup.Shift == null || model.Signup.Shift.DepartmentId != DepartmentId)
				return RedirectToAction("YourShifts");

			model.ShiftDayId = model.Signup.Shift.Days?.FirstOrDefault(x => x != null && x.Day.Date == model.Signup.ShiftDay.Date)?.ShiftDayId;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> AssignToShiftDay(int shiftDayId, string userId, int? groupId, CancellationToken cancellationToken)
		{
			var (day, shift) = await GetShiftDayWithShiftAsync(shiftDayId);

			if (day == null || shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			int? group = groupId > 0 ? groupId : null;

			if (!(await GetScopeAsync()).CanManageShiftGroup(shift, group))
				return Unauthorized();

			if (String.IsNullOrWhiteSpace(userId))
			{
				SetMessage(_localizer["SelectPersonToAdd"], "danger");
				return RedirectToAction("ViewShift", new { shiftDayId });
			}

			var result = await _shiftsService.AssignUserToShiftDayAsync(shiftDayId, userId, group, UserId, cancellationToken, LaborRuleReason());
			var laborGate = result.LaborGate ?? LaborRuleGate.Open;
			if (!laborGate.Proceeds)
				return await LaborRuleConfirmAsync(laborGate, "AssignToShiftDay", Url.Action("ViewShift", new { shiftDayId }),
					("shiftDayId", shiftDayId.ToString(CultureInfo.InvariantCulture)), ("userId", userId), ("groupId", groupId?.ToString(CultureInfo.InvariantCulture)));

			if (result.Success)
			{
				SetMessage(_localizer["PersonAddedToDay"]);
				await LaborRuleCompleteAsync(laborGate, cancellationToken, result.RecordedOverrides);
			}
			else
				SetError(result.Error);

			return RedirectToAction("ViewShift", new { shiftDayId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> RemoveFromShiftDay(int shiftDayId, string userId, string note, CancellationToken cancellationToken)
		{
			var schedule = await _shiftsService.GetShiftDayScheduleAsync(shiftDayId);

			if (schedule?.Shift == null)
				return RedirectToAction("Index");

			if (schedule.Shift.DepartmentId != DepartmentId)
				return Unauthorized();

			var entries = schedule.Roster.Where(x => SameUser(x.UserId, userId)).ToList();

			if (!entries.Any())
			{
				SetError(ShiftActionErrors.NotOnShift);
				return RedirectToAction("ViewShift", new { shiftDayId });
			}

			// The person comes off the whole day, so every slot they hold on it has to be one the caller supervises.
			var scope = await GetScopeAsync();

			if (!entries.All(x => scope.CanManageShiftGroup(schedule.Shift, x.DepartmentGroupId)))
				return Unauthorized();

			var result = await _shiftsService.RemoveUserFromShiftDayAsync(shiftDayId, entries[0].UserId, UserId, note, cancellationToken);

			if (result.Success)
				SetMessage(_localizer["PersonRemovedFromDay"]);
			else
				SetError(result.Error);

			return RedirectToAction("ViewShift", new { shiftDayId });
		}

		#endregion Shift day

		#region Dispatchers on duty

		/// <summary>An eligible dispatcher signs up to dispatch on a day of a Signup shift (pending when the shift requires approval).</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> DispatcherSignup(int shiftDayId, CancellationToken cancellationToken)
		{
			var (day, shift) = await GetShiftDayWithShiftAsync(shiftDayId);

			if (day == null || shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			var result = await _shiftDispatchersService.SignupForDayAsync(DepartmentId, shiftDayId, UserId, cancellationToken);

			if (result != null && result.Success)
				SetMessage(_deskLocalizer[result.Value != null && result.Value.Status == (int)ShiftDispatcherStatuses.PendingApproval ? "DispatcherSignupPending" : "DispatcherSignedUp"]);
			else
				SetDeskError(result);

			return RedirectToAction("ViewShift", new { shiftDayId });
		}

		/// <summary>A dispatcher withdraws their own sign-up for the day; standing roster members are taken off a day by a shift manager.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> DispatcherWithdraw(int shiftDayId, CancellationToken cancellationToken)
		{
			var (day, shift) = await GetShiftDayWithShiftAsync(shiftDayId);

			if (day == null || shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			var roster = await _shiftDispatchersService.GetDayRosterAsync(DepartmentId, shiftDayId) ?? new List<DispatcherDutyWindow>();
			var mine = roster.FirstOrDefault(x => x != null && SameUser(x.UserId, UserId) && x.Source == (int)ShiftDispatcherSources.Signup);

			if (mine == null)
			{
				SetDeskError(DispatcherDeskErrors.NotPermitted);
				return RedirectToAction("ViewShift", new { shiftDayId });
			}

			// The source is rechecked inside the remove so a row a manager re-assigned after the read above is not withdrawn.
			var result = await _shiftDispatchersService.RemoveFromDayAsync(DepartmentId, shiftDayId, UserId, UserId, null,
				(int)ShiftDispatcherSources.Signup, cancellationToken);

			if (result != null && result.Success)
				SetMessage(_deskLocalizer["DispatcherWithdrawn"]);
			else
				SetDeskError(result);

			return RedirectToAction("ViewShift", new { shiftDayId });
		}

		/// <summary>A shift manager puts a dispatcher on one day of the shift.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> DispatcherAssign(int shiftDayId, string userId, bool isSupervisor, CancellationToken cancellationToken)
		{
			var (day, shift) = await GetShiftDayWithShiftAsync(shiftDayId);

			if (day == null || shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			// Dispatchers are not placed in a group, so their day roster belongs to the whole shift.
			if (!(await GetScopeAsync()).CanManageShift(shift))
				return Unauthorized();

			if (String.IsNullOrWhiteSpace(userId))
			{
				SetMessage(_deskLocalizer["SelectDispatcherToAdd"], "danger");
				return RedirectToAction("ViewShift", new { shiftDayId });
			}

			var result = await _shiftDispatchersService.AssignToDayAsync(DepartmentId, shiftDayId, userId, isSupervisor, UserId, cancellationToken);

			if (result != null && result.Success)
				SetMessage(_deskLocalizer["DispatcherAddedToDay"]);
			else
				SetDeskError(result);

			return RedirectToAction("ViewShift", new { shiftDayId });
		}

		/// <summary>A shift manager takes a dispatcher off one day (a standing roster member stays on the other days).</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> DispatcherRemove(int shiftDayId, string userId, string note, CancellationToken cancellationToken)
		{
			var (day, shift) = await GetShiftDayWithShiftAsync(shiftDayId);

			if (day == null || shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!(await GetScopeAsync()).CanManageShift(shift))
				return Unauthorized();

			if (String.IsNullOrWhiteSpace(userId))
				return RedirectToAction("ViewShift", new { shiftDayId });

			var result = await _shiftDispatchersService.RemoveFromDayAsync(DepartmentId, shiftDayId, userId, UserId, TrimNote(note), cancellationToken);

			if (result != null && result.Success)
				SetMessage(_deskLocalizer["DispatcherRemovedFromDay"]);
			else
				SetDeskError(result);

			return RedirectToAction("ViewShift", new { shiftDayId });
		}

		/// <summary>A shift manager approves or denies a pending dispatcher sign-up on the day.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> DispatcherReview(int shiftDayId, string shiftDispatcherId, bool approve, string note, CancellationToken cancellationToken)
		{
			var (day, shift) = await GetShiftDayWithShiftAsync(shiftDayId);

			if (day == null || shift == null)
				return RedirectToAction("Index");

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!(await GetScopeAsync()).CanManageShift(shift))
				return Unauthorized();

			// Only a sign-up waiting on this day: the id comes from the form, so it is matched against the day's own roster.
			var roster = await _shiftDispatchersService.GetDayRosterAsync(DepartmentId, shiftDayId) ?? new List<DispatcherDutyWindow>();

			if (String.IsNullOrWhiteSpace(shiftDispatcherId) ||
			    !roster.Any(x => x != null && x.IsPending && String.Equals(x.ShiftDispatcherId, shiftDispatcherId, StringComparison.OrdinalIgnoreCase)))
			{
				SetDeskError(DispatcherDeskErrors.ItemNotFound);
				return RedirectToAction("ViewShift", new { shiftDayId });
			}

			var result = await _shiftDispatchersService.ReviewSignupAsync(DepartmentId, shiftDispatcherId, approve, UserId, TrimNote(note), cancellationToken);

			if (result != null && result.Success)
				SetMessage(_deskLocalizer[approve ? "DispatcherSignupApproved" : "DispatcherSignupDenied"]);
			else
				SetDeskError(result);

			return RedirectToAction("ViewShift", new { shiftDayId });
		}

		#endregion Dispatchers on duty

		#region Approvals and on duty

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> Approvals()
		{
			var lookups = await GetLookupsAsync();
			var authority = await GetTradeAuthorityAsync(lookups.Scope);

			// Members of a trade approver role decide trades here without supervising a group.
			if (!authority.HasApprovals)
				return Unauthorized();

			var model = new ApprovalsView { Department = lookups.Department };
			var shifts = await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>();
			var pending = await GetPendingApprovalsAsync(lookups.Scope, shifts, authority);

			foreach (var signup in pending.Signups)
			{
				var day = FindDay(signup.Shift, signup.ShiftDay);
				var window = ShiftTimeWindow.GetWindow(signup.ShiftDay, signup.Shift);

				model.Signups.Add(new PendingSignupRow
				{
					ShiftSignupId = signup.ShiftSignupId,
					ShiftDayId = day?.ShiftDayId,
					UserName = lookups.NameFor(signup.UserId),
					Roles = lookups.RoleNamesFor(signup.UserId),
					ShiftName = signup.Shift.Name,
					GroupName = lookups.GroupNameFor(signup.DepartmentGroupId),
					Start = window.Start,
					End = window.End,
					SignupTimestamp = lookups.Department != null ? signup.SignupTimestamp.TimeConverter(lookups.Department) : signup.SignupTimestamp
				});
			}

			foreach (var trade in pending.Trades)
			{
				var source = trade.SourceShiftSignup;
				var day = FindDay(source.Shift, source.ShiftDay);
				var window = ShiftTimeWindow.GetWindow(source.ShiftDay, source.Shift);
				var takerId = !String.IsNullOrWhiteSpace(trade.UserId) ? trade.UserId : trade.TargetShiftSignup?.UserId;

				model.Trades.Add(new PendingTradeRow
				{
					ShiftSignupTradeId = trade.ShiftSignupTradeId,
					ShiftDayId = day?.ShiftDayId,
					ShiftName = source.Shift.Name,
					GroupName = lookups.GroupNameFor(source.DepartmentGroupId),
					Start = window.Start,
					End = window.End,
					RequesterName = lookups.NameFor(source.UserId),
					TakerName = lookups.NameFor(takerId),
					TakerRoles = lookups.RoleNamesFor(takerId),
					SwapBackDay = trade.TargetShiftSignup?.ShiftDay,
					SwapBackShiftName = trade.TargetShiftSignup != null ? shifts.FirstOrDefault(x => x.ShiftId == trade.TargetShiftSignup.ShiftId)?.Name : null,
					Note = trade.Note
				});
			}

			// Every request that has not taken effect in a slot this user supervises or decides, so it can be withdrawn or
			// an applicant picked here.
			var openTrades = (await _shiftsService.GetOpenTradesAsync(DepartmentId) ?? new List<ShiftSignupTrade>())
				.Concat(pending.Trades)
				.GroupBy(x => x.ShiftSignupTradeId)
				.Select(x => x.First());

			foreach (var trade in openTrades)
			{
				var row = await BuildOpenTradeRowAsync(trade, lookups, shifts, authority);

				if (row != null)
					model.OpenTrades.Add(row);
			}

			model.Signups = model.Signups.OrderBy(x => x.Start).ToList();
			model.Trades = model.Trades.OrderBy(x => x.Start).ToList();
			model.OpenTrades = model.OpenTrades.OrderBy(x => x.Start).ToList();

			return View(model);
		}

		/// <summary>
		/// A supervisor withdraws a trade request that has not taken effect (open, or waiting for approval). The requester
		/// and everyone who applied are told.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> CancelTrade(int shiftSignupTradeId, int? shiftDayId, CancellationToken cancellationToken)
		{
			var trade = await _shiftsService.GetShiftTradeByIdAsync(shiftSignupTradeId);

			if (trade == null)
			{
				SetError(ShiftActionErrors.NotFound);
				return ReturnAfterReview(shiftDayId);
			}

			if (trade.GetDepartmentId() != DepartmentId)
				return Unauthorized();

			var scope = await GetScopeAsync();
			var isRequester = SameUser(trade.GetSourceUserId(), UserId);

			if (!isRequester && !CanSuperviseTrade(scope, trade))
				return Unauthorized();

			var result = await _shiftsService.CancelTradeAsync(shiftSignupTradeId, UserId, !isRequester, cancellationToken);

			if (result.Success)
				SetMessage(_localizer["TradeCancelled"]);
			else
				SetError(result.Error);

			return ReturnAfterReview(shiftDayId);
		}

		private static bool CanSuperviseTrade(ShiftManagementScope scope, ShiftSignupTrade trade)
		{
			if (scope == null || trade == null)
				return false;

			if (trade.IsWorkshiftTrade())
				return scope.AllGroups || scope.CanManageGroup(trade.DepartmentGroupId);

			var shift = trade.SourceShiftSignup?.Shift;

			return shift != null && scope.CanManageShiftGroup(shift, trade.SourceShiftSignup.DepartmentGroupId);
		}

		/// <summary>
		/// A trade request for the approvals page: one the user supervises can be withdrawn, and one they decide as an
		/// approver can have its applicant picked. Neither, and it is not listed.
		/// </summary>
		private async Task<OpenTradeRow> BuildOpenTradeRowAsync(ShiftSignupTrade trade, ShiftLookups lookups, List<Shift> shifts, ShiftTradeAuthority authority)
		{
			if (trade == null || trade.IsTradeComplete())
				return null;

			var row = new OpenTradeRow
			{
				ShiftSignupTradeId = trade.ShiftSignupTradeId,
				GroupName = lookups.GroupNameFor(trade.GetDepartmentGroupId()),
				RequesterName = lookups.NameFor(trade.GetSourceUserId()),
				ApplicantNames = (trade.Users ?? new List<ShiftSignupTradeUser>()).Where(x => x.Offered && !x.Declined).Select(x => lookups.NameFor(x.UserId)).ToList(),
				IsOpen = trade.IsOpen,
				ApprovalPending = trade.ApprovalPending && !trade.Denied,
				Note = trade.Note
			};

			if (trade.IsWorkshiftTrade())
			{
				// Static shift day applicants are picked in the apps; the web pick page is for shift signups.
				if (!lookups.Scope.AllGroups && !lookups.Scope.CanManageGroup(trade.DepartmentGroupId))
					return null;

				row.CanCancel = true;

				var staffing = await _shiftStaffingService.GetWorkshiftDayStaffingAsync(trade.WorkshiftDayId);

				if (staffing == null || staffing.IsOver)
					return null;

				row.ShiftName = staffing.Name;
				row.Start = staffing.Start;
				row.End = staffing.End;

				return row;
			}

			var source = trade.SourceShiftSignup;
			var shift = source != null ? shifts.FirstOrDefault(x => x.ShiftId == source.ShiftId) ?? source.Shift : null;

			if (shift == null)
				return null;

			row.CanCancel = lookups.Scope.CanManageShiftGroup(shift, source.DepartmentGroupId);
			row.CanPick = trade.IsOpenForOffers() && row.ApplicantNames.Any() && authority.IsApprover(shift, source.DepartmentGroupId);

			if (!row.CanCancel && !row.CanPick)
				return null;

			var day = FindDay(shift, source.ShiftDay);
			var window = ShiftTimeWindow.GetWindow(source.ShiftDay, shift);

			if (lookups.Department != null && DateTime.UtcNow.TimeConverter(lookups.Department) >= window.End)
				return null;

			row.ShiftDayId = day?.ShiftDayId;
			row.ShiftName = shift.Name;
			row.Start = window.Start;
			row.End = window.End;

			return row;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> ReviewSignup(int shiftSignupId, bool approve, string note, int? shiftDayId, CancellationToken cancellationToken)
		{
			var signup = await _shiftsService.GetShiftSignupByIdAsync(shiftSignupId);
			var shift = signup != null ? await _shiftsService.GetShiftByIdAsync(signup.ShiftId) : null;

			if (shift == null)
			{
				SetError(ShiftActionErrors.NotFound);
				return ReturnAfterReview(shiftDayId);
			}

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!(await GetScopeAsync()).CanManageShiftGroup(shift, signup.DepartmentGroupId))
				return Unauthorized();

			var result = await _shiftsService.ReviewShiftSignupAsync(shiftSignupId, approve, UserId, note, cancellationToken);

			if (result.Success)
				SetMessage(approve ? _localizer["SignupApproved"] : _localizer["SignupDenied"]);
			else
				SetError(result.Error);

			return ReturnAfterReview(shiftDayId);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> ReviewTrade(int shiftSignupTradeId, bool approve, string note, int? shiftDayId, CancellationToken cancellationToken)
		{
			var trade = await _shiftsService.GetShiftTradeByIdAsync(shiftSignupTradeId);
			var source = trade?.SourceShiftSignup;
			var shift = source != null ? await _shiftsService.GetShiftByIdAsync(source.ShiftId) : null;

			if (shift == null)
			{
				SetError(ShiftActionErrors.NotFound);
				return ReturnAfterReview(shiftDayId);
			}

			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			// Who may approve a trade is the department's trade approver setting, not only group supervision.
			if (!(await GetTradeAuthorityAsync()).IsApprover(shift, source.DepartmentGroupId))
				return Unauthorized();

			// Approving completes the trade: the labor rules are checked for whoever receives a day (Shifts SM4).
			var laborGate = approve ? await LaborRuleTradeGateAsync(trade, null, null, cancellationToken) : LaborRuleGate.Open;
			if (!laborGate.Proceeds)
				return await LaborRuleConfirmAsync(laborGate, "ReviewTrade",
					shiftDayId > 0 ? Url.Action("ViewShift", new { shiftDayId }) : Url.Action("Approvals"),
					("shiftSignupTradeId", shiftSignupTradeId.ToString(CultureInfo.InvariantCulture)), ("approve", "true"), ("note", note),
					("shiftDayId", shiftDayId?.ToString(CultureInfo.InvariantCulture)));

			// Plan §20: the approval is an L1 signature, taken after the checks above and voided when the approval is not recorded.
			SignatureResult signature = null;
			if (_signatures != null && Resgrid.Services.Signatures.ShiftTradeApprovalSignature.NeedsSignature(trade, approve))
			{
				signature = await Resgrid.Services.Signatures.ShiftTradeApprovalSignature.SignAsync(_signatures, DepartmentId, trade,
					SignatureProof.SessionOnly(UserId, IpAddressHelper.GetRequestIP(Request, true), Request?.Headers["User-Agent"].ToString()), cancellationToken);
				if (signature?.Succeeded != true)
				{
					SetMessage(Resgrid.Services.Signatures.OperationalSignatures.RefusalText(signature), "danger");
					return ReturnAfterReview(shiftDayId);
				}
			}

			var result = await _shiftsService.ReviewTradeAsync(shiftSignupTradeId, approve, UserId, note, cancellationToken);

			if (result.Success)
			{
				SetMessage(approve ? _localizer["TradeApproved"] : _localizer["TradeDenied"]);
				await LaborRuleCompleteAsync(laborGate, cancellationToken);
			}
			else
			{
				await Resgrid.Services.Signatures.OperationalSignatures.VoidQuietlyAsync(_signatures, DepartmentId, signature, UserId,
					"approval_not_recorded: " + result.Error);
				SetError(result.Error);
			}

			return ReturnAfterReview(shiftDayId);
		}

		/// <summary>
		/// Who is on duty right now, for dispatchers: approved roster entries on every running shift day, with single-day
		/// edits and completed trades applied.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> OnDuty()
		{
			var lookups = await GetLookupsAsync(includeScope: false);
			var model = new OnDutyView { Department = lookups.Department, LocalNow = lookups.LocalNow };
			var schedules = await _shiftsService.GetActiveShiftDaySchedulesAsync(DepartmentId, DateTime.UtcNow) ?? new List<ShiftDaySchedule>();

			foreach (var schedule in schedules.Where(x => x?.Shift != null && x.Day != null).OrderBy(x => x.Day.Start).ThenBy(x => x.Shift.Name))
			{
				var shiftView = new OnDutyShiftView
				{
					ShiftId = schedule.Shift.ShiftId,
					ShiftDayId = schedule.Day.ShiftDayId,
					ShiftName = schedule.Shift.Name,
					Color = schedule.Shift.Color,
					Start = schedule.Day.Start,
					End = schedule.Day.End,
					OpenSlots = schedule.OpenSlots()
				};

				var onDuty = schedule.Roster.Where(x => x.IsOnDuty()).ToList();
				var shiftGroupIds = (schedule.Shift.Groups ?? new List<ShiftGroup>()).Where(x => x != null).Select(x => (int?)x.DepartmentGroupId).ToList();

				// The shift's own groups first (shown even when nobody is on them), then anyone placed in another group,
				// then people with no group.
				var groupIds = shiftGroupIds
					.Concat(onDuty.Where(x => x.DepartmentGroupId.HasValue).Select(x => x.DepartmentGroupId))
					.Distinct()
					.ToList();

				if (onDuty.Any(x => !x.DepartmentGroupId.HasValue))
					groupIds.Add(null);

				foreach (var groupId in groupIds)
				{
					var groupView = new OnDutyGroupView
					{
						GroupId = groupId,
						GroupName = groupId.HasValue ? lookups.GroupNameFor(groupId) : _localizer["NoGroup"].Value
					};

					foreach (var entry in onDuty.Where(x => x.DepartmentGroupId == groupId).OrderBy(x => lookups.NameFor(x.UserId)))
					{
						if (groupView.People.Any(x => SameUser(x.UserId, entry.UserId)))
							continue;

						groupView.People.Add(new OnDutyPersonView
						{
							UserId = entry.UserId,
							Name = lookups.NameFor(entry.UserId),
							Roles = lookups.RoleNamesFor(entry.UserId),
							Source = entry.Source,
							TradedFromName = entry.TradedFromUserId != null ? lookups.NameFor(entry.TradedFromUserId) : null
						});
					}

					shiftView.Groups.Add(groupView);
				}

				model.Shifts.Add(shiftView);
			}

			model.Dispatch = await BuildOnDutyDispatchersAsync(lookups);

			return View(model);
		}

		#endregion Approvals and on duty

		#region Your shifts and trades

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> YourShifts()
		{
			var lookups = await GetLookupsAsync(includeScope: false);
			var model = new YourShiftsView
			{
				Department = lookups.Department,
				LocalNow = lookups.LocalNow,
				UserId = UserId,
				Names = lookups.Names,
				GroupNames = lookups.GroupNames
			};

			// When only approvers decide trades, a requester who isn't one has nothing to pick (FinishTrade refuses them).
			var authority = await GetTradeAuthorityAsync();
			model.CanPickOwnTrades = authority.Settings?.Requester == true || authority.IsDepartmentApprover;

			// A member of several departments has signups in each; this page is for the active one.
			// Denied rows (refused requests, removals and SM2 waitlist rows, all stored denied) hold no slot: removals and refusals are
			// listed below from the schedules.
			model.Signups = (await _shiftsService.GetShiftSignupsForUserAsync(UserId) ?? new List<ShiftSignup>())
				.Where(x => x?.Shift != null && x.Shift.DepartmentId == DepartmentId && !x.Denied)
				.GroupBy(x => x.ShiftSignupId)
				.Select(x => x.First())
				.OrderBy(x => x.ShiftDay)
				.ToList();

			model.Trades = (await _shiftsService.GetOpenTradeRequestsForUserAsync(UserId) ?? new List<ShiftSignupTrade>())
				.Where(x => x?.SourceShiftSignup?.Shift != null && x.SourceShiftSignup.Shift.DepartmentId == DepartmentId)
				.OrderBy(x => x.SourceShiftSignup.ShiftDay)
				.ToList();

			foreach (var signup in model.Signups)
			{
				var day = FindDay(signup.Shift, signup.ShiftDay);

				if (day != null)
					model.ShiftDayIds[signup.ShiftSignupId] = day.ShiftDayId;
			}

			// Signups are listed without the denied ones, so days a supervisor turned down or took the caller off come from
			// the schedules. One rule with the workspace My schedule (Resgrid.Model.Roster.RemovedShiftDays): waitlist rows are not listed,
			// and someone put back on the day is on its roster again and not listed.
			var (removedFrom, removedTo) = Resgrid.Model.Roster.RemovedShiftDays.Window(lookups.LocalNow.Date);
			var schedules = await _shiftsService.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, removedFrom, removedTo) ?? new List<ShiftDaySchedule>();

			foreach (var removed in Resgrid.Model.Roster.RemovedShiftDays.ForMember(schedules, UserId, DepartmentId))
			{
				removed.Signup.Shift = removed.Schedule.Shift;
				model.RemovedSignups.Add(removed.Signup);
				model.ShiftDayIds[removed.Signup.ShiftSignupId] = removed.Schedule.Day.ShiftDayId;
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> DeclineShiftDay(int shiftSignupId, CancellationToken cancellationToken)
		{
			var (signup, denied) = await GetDeletableSignupAsync(shiftSignupId);

			if (denied != null)
				return denied;

			if (signup != null)
				await DeleteSignupUnlessTradedAsync(signup, cancellationToken);

			return RedirectToAction("YourShifts");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> RequestTrade(int shiftSignUpId)
		{
			var model = new RequestTradeView();
			model.Signup = await _shiftsService.GetShiftSignupByIdAsync(shiftSignUpId);

			if (model.Signup == null)
				return RedirectToAction("YourShifts");

			// A trade is offered on your own signup, so only its owner gets this page.
			if (!SameUser(model.Signup.UserId, UserId))
				return Unauthorized();

			var shift = await _shiftsService.GetShiftByIdAsync(model.Signup.ShiftId);

			if (shift == null || shift.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!model.Signup.IsActive())
			{
				SetMessage(_localizer["TradeNeedsApprovedSignup"], "warning");
				return RedirectToAction("YourShifts");
			}

			model.Signup.Shift = shift;
			model.ShiftDay = await _shiftsService.GetShiftDayForSignupAsync(shiftSignUpId);

			if (model.ShiftDay == null)
				return RedirectToAction("YourShifts");

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> RequestTrade(RequestTradeView model, IFormCollection form, CancellationToken cancellationToken)
		{
			if (model?.Signup == null)
				return RedirectToAction("YourShifts");

			// The posted Signup only carries its id, so the entity's [Required] members always fail binding validation;
			// everything is checked against the database copy below instead.
			ModelState.Clear();

			var shiftSignupId = model.Signup.ShiftSignupId;
			model.Signup = await _shiftsService.GetShiftSignupByIdAsync(shiftSignupId);

			if (model.Signup == null)
				return RedirectToAction("YourShifts");

			if (!SameUser(model.Signup.UserId, UserId))
				return Unauthorized();

			var shift = await _shiftsService.GetShiftByIdAsync(model.Signup.ShiftId);

			if (shift == null || shift.DepartmentId != DepartmentId)
				return Unauthorized();

			model.Signup.Shift = shift;
			model.ShiftDay = await _shiftsService.GetShiftDayForSignupAsync(shiftSignupId);

			var users = SplitValues(form["users"]);

			if (!users.Any())
			{
				ModelState.AddModelError("users", _localizer["TradeUsersRequired"]);
			}
			else
			{
				var result = await _shiftsService.RequestTradeForSignupAsync(shiftSignupId, UserId, users, model.Note, cancellationToken);

				if (result.Success)
				{
					SetMessage(_localizer["TradeRequested"]);
					return RedirectToAction("YourShifts");
				}

				ModelState.AddModelError("", ErrorText(result.Error));
			}

			if (model.ShiftDay == null)
				return RedirectToAction("YourShifts");

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> ProcessTrade(int shiftSignupTradeId)
		{
			var trade = await _shiftsService.GetShiftTradeByIdAsync(shiftSignupTradeId);

			if (trade == null)
				return RedirectToAction("YourShifts");

			var denied = CheckTradeParticipant(trade);

			if (denied != null)
				return denied;

			// Once the requester has picked an offer (and no supervisor has denied it) there is nothing left to answer.
			if (trade.HasSelection() && !trade.Denied)
			{
				SetMessage(_localizer["TradeAlreadyFilled"], "info");
				return RedirectToAction("YourShifts");
			}

			return View(await BuildProcessTradeViewAsync(trade));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> ProcessTrade(ProcessTradeView model, IFormCollection form, CancellationToken cancellationToken)
		{
			var tradeId = model?.Trade?.ShiftSignupTradeId ?? 0;

			if (tradeId <= 0)
				int.TryParse(form["shiftSignupTradeId"], out tradeId);

			var trade = await _shiftsService.GetShiftTradeByIdAsync(tradeId);

			if (trade == null)
				return RedirectToAction("YourShifts");

			var denied = CheckTradeParticipant(trade);

			if (denied != null)
				return denied;

			var offered = SplitValues(form["dates"])
				.Select(x => int.TryParse(x, out var id) ? id : 0)
				.Where(x => x > 0)
				.Distinct()
				.ToList();

			var result = await _shiftsService.RespondToTradeAsync(trade.ShiftSignupTradeId, UserId, true, form["note"], offered, cancellationToken);

			if (result.Success)
			{
				SetMessage(_localizer["TradeResponseSent"]);
				return RedirectToAction("YourShifts");
			}

			ModelState.Clear();
			ModelState.AddModelError("", ErrorText(result.Error));

			return View(await BuildProcessTradeViewAsync(trade));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> RejectTrade(int shiftSignupTradeId, string note, CancellationToken cancellationToken)
		{
			var trade = await _shiftsService.GetShiftTradeByIdAsync(shiftSignupTradeId);

			if (trade == null)
				return RedirectToAction("YourShifts");

			var denied = CheckTradeParticipant(trade);

			if (denied != null)
				return denied;

			var result = await _shiftsService.RespondToTradeAsync(shiftSignupTradeId, UserId, false, note, null, cancellationToken);

			if (result.Success)
				SetMessage(_localizer["TradeDeclinedMessage"]);
			else
				SetError(result.Error);

			return RedirectToAction("YourShifts");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> FinishTrade(int shiftSignupTradeId)
		{
			var trade = await _shiftsService.GetShiftTradeByIdAsync(shiftSignupTradeId);

			if (trade == null)
				return RedirectToAction("YourShifts");

			if (!(await CanUserFinishTradeAsync(trade)).Allowed)
				return Unauthorized();

			return View(await BuildFinishTradeViewAsync(trade));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> FinishTrade(FinishTradeView model, string acceptedUserId, int? targetShiftSignupId, CancellationToken cancellationToken)
		{
			if (model?.Trade == null)
				return RedirectToAction("YourShifts");

			var trade = await _shiftsService.GetShiftTradeByIdAsync(model.Trade.ShiftSignupTradeId);

			if (trade == null)
				return RedirectToAction("YourShifts");

			// Authorize against the trade loaded from the database, never the one posted in the form.
			var access = await CanUserFinishTradeAsync(trade);

			if (!access.Allowed)
				return Unauthorized();

			if (String.IsNullOrWhiteSpace(acceptedUserId) && !(targetShiftSignupId > 0))
			{
				var view = await BuildFinishTradeViewAsync(trade);
				view.Message = _localizer["FinishTradeSelectOffer"];
				return View(view);
			}

			// Labor rules (Shifts SM4): the taker receives the source day in place of the day they give (a swap checks the requester too).
			var laborGate = await LaborRuleTradeGateAsync(trade, targetShiftSignupId > 0 ? null : acceptedUserId,
				targetShiftSignupId > 0 ? targetShiftSignupId : null, cancellationToken);
			if (!laborGate.Proceeds)
				return await LaborRuleConfirmAsync(laborGate, "FinishTrade", Url.Action("FinishTrade", new { shiftSignupTradeId = trade.ShiftSignupTradeId }),
					("Trade.ShiftSignupTradeId", trade.ShiftSignupTradeId.ToString(CultureInfo.InvariantCulture)),
					targetShiftSignupId > 0 ? ("targetShiftSignupId", targetShiftSignupId.Value.ToString(CultureInfo.InvariantCulture)) : ("acceptedUserId", acceptedUserId));

			// The service checks the pick against the offers actually made on this trade. An approver's pick is the approval.
			var result = await _shiftsService.PickTradeOfferAsync(trade.ShiftSignupTradeId, UserId, access.AsApprover,
				targetShiftSignupId > 0 ? null : acceptedUserId, targetShiftSignupId > 0 ? targetShiftSignupId : null, cancellationToken);

			if (!result.Success)
			{
				var view = await BuildFinishTradeViewAsync(trade);
				view.Message = ErrorText(result.Error);
				return View(view);
			}

			if (result.Item?.ApprovalPending == true)
				SetMessage(_localizer["TradeWaitingForApproval"], "info");
			else
				SetMessage(_localizer["TradeCompleted"]);

			await LaborRuleCompleteAsync(laborGate, cancellationToken);

			// An approver picking for someone else came from the approvals page.
			return access.AsApprover && !SameUser(trade.GetSourceUserId(), UserId) ? RedirectToAction("Approvals") : RedirectToAction("YourShifts");
		}

		#endregion Your shifts and trades

		#region Shift staffing

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> ShiftStaffing(int? shiftId = null, string workshiftId = null, string day = null)
		{
			var scope = await GetScopeAsync();

			if (!scope.IsSupervisor)
				return Unauthorized();

			var model = new ShiftStaffingView();
			await SetShiftStaffingModel(model, scope);

			// A link (or the redirect after saving) can open the page on a day; one the caller can't staff is ignored.
			if (!String.IsNullOrWhiteSpace(workshiftId) && model.CanStaffWorkshifts && model.Workshifts.Any(x => x.WorkshiftId == workshiftId))
			{
				model.StaffingKind = ShiftStaffingView.WorkshiftKind;
				model.WorkshiftId = workshiftId;
			}
			else if (shiftId.HasValue && model.Shifts.Any(x => x.ShiftId == shiftId.Value))
			{
				model.ShiftId = shiftId.Value;
			}

			if (TryParseShiftDate(day, out var date))
				model.Day = date.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> ShiftStaffing(ShiftStaffingView model, IFormCollection form, CancellationToken cancellationToken)
		{
			var scope = await GetScopeAsync();

			if (!scope.IsSupervisor)
				return Unauthorized();

			model = model ?? new ShiftStaffingView();

			if (model.StaffingKind == ShiftStaffingView.WorkshiftKind)
				return await SetWorkshiftStaffingAsync(model, form, scope, cancellationToken);

			var shift = model.ShiftId > 0 ? await _shiftsService.GetShiftByIdAsync(model.ShiftId) : null;

			if (shift != null && shift.DepartmentId != DepartmentId)
				return Unauthorized();

			if (shift != null && !scope.CanSuperviseShift(shift))
				return Unauthorized();

			if (shift == null)
				ModelState.AddModelError("ShiftId", _localizer["ShiftStaffingSelectShift"]);

			ShiftDay shiftDay = null;

			// The picker posts MM/dd/yyyy whatever the server culture is.
			if (!TryParseShiftDate(form["shiftDayPicker"], out var date))
			{
				ModelState.AddModelError("shiftDayPicker", _localizer["ShiftStaffingSelectDay"]);
			}
			else if (shift != null)
			{
				shiftDay = FindDay(shift, date);

				if (shiftDay == null)
					ModelState.AddModelError("shiftDayPicker", _localizer["ShiftStaffingSelectDay"]);
			}

			var selections = ReadPersonnel(form);

			// Every slot the form puts someone in has to be one the caller supervises; a slot with no group needs the
			// whole shift.
			if (shift != null && selections.Any(x => !scope.CanManageShiftGroup(shift, x.GroupId)))
				return Unauthorized();

			if (ModelState.IsValid && shift != null && shiftDay != null)
			{
				var personnel = selections.Select(x => new ShiftDayStaffingPerson { UserId = x.UserId, DepartmentGroupId = x.GroupId }).ToList();

				// The service keeps the slots outside the caller's groups as they are and brings the day's roster in line
				// until the day is over; an ended day just records who worked it.
				var result = await _shiftStaffingService.SetShiftDayStaffingAsync(DepartmentId, shiftDay.ShiftDayId, personnel, model.Note, UserId, scope,
					cancellationToken);

				if (!result.Success)
				{
					if (result.Error == ShiftActionErrors.NotAllowed)
						return Unauthorized();

					ModelState.AddModelError("", ErrorText(result.Error));
				}
				else
				{
					var saved = result.Item;

					if (saved.RosterErrors.Any())
					{
						var names = await GetNamesAsync();
						var errors = saved.RosterErrors.Select(x => $"{NameFor(names, x.Key)}: {ErrorText(x.Value)}");

						SetMessage(String.Format(_localizer["StaffingSavedWithErrorsFormat"].Value, saved.RosterAdded, saved.RosterRemoved, String.Join("; ", errors)), "warning");
					}
					else
					{
						SetMessage(String.Format(_localizer["StaffingSavedFormat"].Value, saved.RosterAdded, saved.RosterRemoved));
					}

					return RedirectToAction("ShiftStaffing", new { shiftId = shift.ShiftId, day = shiftDay.Day.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture) });
				}
			}

			await SetShiftStaffingModel(model, scope);

			return View(model);
		}

		/// <summary>
		/// Static shift (workshift) staffing posts unitPersonnel_{unitId} for each of its units. Static shifts are a
		/// department-wide schedule, so only department-wide supervisors staff them.
		/// </summary>
		private async Task<IActionResult> SetWorkshiftStaffingAsync(ShiftStaffingView model, IFormCollection form, ShiftManagementScope scope,
			CancellationToken cancellationToken)
		{
			if (!scope.AllGroups)
				return Unauthorized();

			var workshift = !String.IsNullOrWhiteSpace(model.WorkshiftId) ? await _workshiftsService.GetWorkshiftByIdAsync(model.WorkshiftId) : null;

			if (workshift != null && workshift.DepartmentId != DepartmentId)
				return Unauthorized();

			if (workshift == null || workshift.DeletedOn != null)
				ModelState.AddModelError("WorkshiftId", _localizer["StaffingSelectStaticShift"]);

			WorkshiftDay workshiftDay = null;

			if (!TryParseShiftDate(form["shiftDayPicker"], out var date))
				ModelState.AddModelError("shiftDayPicker", _localizer["ShiftStaffingSelectDay"]);
			else if (workshift != null)
			{
				workshiftDay = await FindWorkshiftDayAsync(workshift, date);

				if (workshiftDay == null)
					ModelState.AddModelError("shiftDayPicker", _localizer["ShiftStaffingSelectDay"]);
			}

			if (ModelState.IsValid && workshiftDay != null)
			{
				var result = await _shiftStaffingService.SetWorkshiftDayStaffingAsync(DepartmentId, workshiftDay.WorkshiftDayId, ReadUnitPersonnel(form), UserId,
					cancellationToken);

				if (result.Success)
				{
					SetMessage(String.Format(_localizer["StaffingWorkshiftSavedFormat"].Value, result.Item));

					return RedirectToAction("ShiftStaffing", new { workshiftId = workshift.WorkshiftId, day = date.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture) });
				}

				if (result.Error == ShiftActionErrors.NotAllowed)
					return Unauthorized();

				ModelState.AddModelError("", ErrorText(result.Error));
			}

			await SetShiftStaffingModel(model, scope);

			return View("ShiftStaffing", model);
		}

		/// <summary>
		/// Drops the approved staffing of a shift day (kind "shift") or static shift day (kind "workshift") so it is
		/// staffed automatically again.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> ClearShiftStaffing(string staffingKind, int shiftId, string workshiftId, string day, CancellationToken cancellationToken)
		{
			var scope = await GetScopeAsync();

			if (!scope.IsSupervisor || !TryParseShiftDate(day, out var date))
				return Unauthorized();

			var dayText = date.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
			ShiftActionErrors error;

			if (staffingKind == ShiftStaffingView.WorkshiftKind)
			{
				if (!scope.AllGroups)
					return Unauthorized();

				var workshift = !String.IsNullOrWhiteSpace(workshiftId) ? await _workshiftsService.GetWorkshiftByIdAsync(workshiftId) : null;

				if (workshift == null || workshift.DepartmentId != DepartmentId)
					return Unauthorized();

				var workshiftDay = await FindWorkshiftDayAsync(workshift, date);
				error = workshiftDay == null
					? ShiftActionErrors.NotFound
					: (await _shiftStaffingService.ClearWorkshiftDayStaffingAsync(DepartmentId, workshiftDay.WorkshiftDayId, cancellationToken)).Error;

				SetClearMessage(error);

				return RedirectToAction("ShiftStaffing", new { workshiftId, day = dayText });
			}

			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);

			if (shift == null || shift.DepartmentId != DepartmentId || !scope.CanManageShift(shift))
				return Unauthorized();

			var shiftDay = FindDay(shift, date);
			error = shiftDay == null
				? ShiftActionErrors.NotFound
				: (await _shiftStaffingService.ClearShiftDayStaffingAsync(DepartmentId, shiftDay.ShiftDayId, scope, cancellationToken)).Error;

			if (error == ShiftActionErrors.NotAllowed)
				return Unauthorized();

			SetClearMessage(error);

			return RedirectToAction("ShiftStaffing", new { shiftId, day = dayText });
		}

		/// <summary>
		/// Every shift and static shift day between start and end (MM/dd/yyyy, inclusive, at most 62 days) with how it is
		/// staffed, for the staffing page's day list. Only shifts the caller supervises; static shifts for department-wide
		/// supervisors.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetStaffingOverview(string start = null, string end = null)
		{
			var scope = await GetScopeAsync();

			if (!scope.IsSupervisor)
				return Unauthorized();

			var lookups = await GetLookupsAsync(includeScope: false);
			var startDate = TryParseShiftDate(start, out var parsedStart) ? parsedStart : lookups.LocalNow.Date.AddDays(-7);
			var endDate = TryParseShiftDate(end, out var parsedEnd) ? parsedEnd : lookups.LocalNow.Date.AddDays(7);

			if (endDate < startDate)
				(startDate, endDate) = (endDate, startDate);

			if ((endDate - startDate).TotalDays > MaxStaffingOverviewDays)
				endDate = startDate.AddDays(MaxStaffingOverviewDays);

			var shifts = (await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>()).Where(x => x != null).ToDictionary(x => x.ShiftId);
			var occurrences = await _shiftStaffingService.GetStaffingForRangeAsync(DepartmentId, startDate, endDate.AddDays(1)) ?? new List<ShiftDayStaffing>();

			var rows = occurrences
				.Where(x => x.ShiftType == StaffedShiftTypes.Workshift
					? scope.AllGroups
					: x.ShiftId.HasValue && shifts.TryGetValue(x.ShiftId.Value, out var shift) && scope.CanSuperviseShift(shift))
				// A night shift that started the evening before the range overlaps it but belongs to the day before.
				.Where(x => x.Day >= startDate && x.Day <= endDate)
				.Select(x => ToStaffingSummaryJson(x, lookups))
				.ToList();

			return Json(rows);
		}

		/// <summary>One shift day's staffing (automatic and approved) for the staffing editor.</summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetShiftDayStaffing(int shiftId, string day)
		{
			var scope = await GetScopeAsync();
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);

			if (shift == null || shift.DepartmentId != DepartmentId || !scope.CanSuperviseShift(shift))
				return Unauthorized();

			var shiftDay = TryParseShiftDate(day, out var date) ? FindDay(shift, date) : null;
			var staffing = shiftDay != null ? await _shiftStaffingService.GetShiftDayStaffingAsync(shiftDay.ShiftDayId) : null;

			if (staffing == null)
				return Json(new { Found = false });

			var lookups = await GetLookupsAsync(includeScope: false);
			var groups = (shift.Groups ?? new List<ShiftGroup>()).Where(x => x != null)
				.Select(x => new { Id = x.DepartmentGroupId, Name = lookups.GroupNameFor(x.DepartmentGroupId), CanManage = scope.CanManageGroup(x.DepartmentGroupId) })
				.ToList();

			return Json(new
			{
				Found = true,
				Summary = ToStaffingSummaryJson(staffing, lookups),
				Note = staffing.Note,
				CanClear = staffing.Source == ShiftStaffingSources.Manual && scope.CanManageShift(shift),
				CanSetNonGroup = scope.CanManageShift(shift),
				Groups = groups,
				Automatic = staffing.AutomaticPersonnel.Select(x => ToStaffingPersonJson(x, lookups)).ToList(),
				Personnel = staffing.Personnel.Select(x => ToStaffingPersonJson(x, lookups)).ToList(),
				Added = staffing.AddedUserIds().Select(x => lookups.NameFor(x)).ToList(),
				Removed = staffing.RemovedUserIds().Select(x => lookups.NameFor(x)).ToList()
			});
		}

		/// <summary>The days of a static shift, for the staffing page's date picker.</summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetWorkshiftDays(string workshiftId)
		{
			var scope = await GetScopeAsync();
			var workshift = !String.IsNullOrWhiteSpace(workshiftId) ? await _workshiftsService.GetWorkshiftByIdAsync(workshiftId) : null;

			if (!scope.AllGroups || workshift == null || workshift.DepartmentId != DepartmentId)
				return Unauthorized();

			var department = await _departmentService.GetDepartmentByIdAsync(DepartmentId, false);
			var days = (await LoadWorkshiftDaysAsync(workshift))
				.Select(x => new { Day = LocalWorkshiftDate(x, department).ToString("MM/dd/yyyy", CultureInfo.InvariantCulture) })
				.ToList();

			return Json(days);
		}

		/// <summary>One static shift day's staffing per unit (automatic crew and approved) for the staffing editor.</summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetWorkshiftDayStaffing(string workshiftId, string day)
		{
			var scope = await GetScopeAsync();
			var workshift = !String.IsNullOrWhiteSpace(workshiftId) ? await _workshiftsService.GetWorkshiftByIdAsync(workshiftId) : null;

			if (!scope.AllGroups || workshift == null || workshift.DepartmentId != DepartmentId)
				return Unauthorized();

			var workshiftDay = TryParseShiftDate(day, out var date) ? await FindWorkshiftDayAsync(workshift, date) : null;
			var staffing = workshiftDay != null ? await _shiftStaffingService.GetWorkshiftDayStaffingAsync(workshiftDay.WorkshiftDayId) : null;

			if (staffing == null)
				return Json(new { Found = false });

			var lookups = await GetLookupsAsync(includeScope: false);
			var unitNames = (await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(DepartmentId) ?? new List<Unit>())
				.Where(x => x != null)
				.GroupBy(x => x.UnitId)
				.ToDictionary(x => x.Key, x => x.First().Name);

			var units = (workshift.Entities ?? new List<WorkshiftEntity>())
				.Select(x => int.TryParse(x?.BackingId, out var unitId) ? unitId : 0)
				.Where(x => x > 0)
				.Distinct()
				.Select(unitId => new
				{
					UnitId = unitId,
					Name = unitNames.TryGetValue(unitId, out var name) ? name : lookups.UnknownName,
					Automatic = staffing.AutomaticPersonnel.Where(x => x.UnitId == unitId).Select(x => ToStaffingPersonJson(x, lookups)).ToList(),
					Personnel = staffing.Personnel.Where(x => x.UnitId == unitId).Select(x => ToStaffingPersonJson(x, lookups)).ToList()
				})
				.ToList();

			return Json(new
			{
				Found = true,
				Summary = ToStaffingSummaryJson(staffing, lookups),
				CanClear = staffing.Source == ShiftStaffingSources.Manual,
				Units = units,
				Added = staffing.AddedUserIds().Select(x => lookups.NameFor(x)).ToList(),
				Removed = staffing.RemovedUserIds().Select(x => lookups.NameFor(x)).ToList()
			});
		}

		private async Task SetShiftStaffingModel(ShiftStaffingView model, ShiftManagementScope scope)
		{
			var shifts = await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>();

			model.Shifts = shifts.Where(x => x != null && scope.CanSuperviseShift(x)).ToList();
			model.IsDepartmentAdmin = scope.AllGroups;
			model.CanStaffWorkshifts = scope.AllGroups;
			model.ManageableGroupIds = scope.AllGroups ? new List<int>() : scope.GroupIds.ToList();
			model.GroupId = scope.AllGroups ? 0 : scope.GroupIds.FirstOrDefault();
			model.CurrentUnitRoles = new Dictionary<int, List<UnitStateRole>>();
			model.Workshifts = scope.AllGroups
				? (await _workshiftsService.GetAllWorkshiftsByDepartmentAsync(DepartmentId) ?? new List<Workshift>()).Where(x => x != null && x.DeletedOn == null).OrderBy(x => x.Name).ToList()
				: new List<Workshift>();

			if (model.StaffingKind != ShiftStaffingView.WorkshiftKind)
				model.StaffingKind = ShiftStaffingView.ShiftKind;
		}

		private void SetClearMessage(ShiftActionErrors error)
		{
			if (error == ShiftActionErrors.None)
				SetMessage(_localizer["StaffingCleared"]);
			else
				SetMessage(ErrorText(error), "warning");
		}

		private object ToStaffingSummaryJson(ShiftDayStaffing staffing, ShiftLookups lookups)
		{
			var department = lookups.Department ?? new Department();

			return new
			{
				Key = staffing.Key,
				Kind = staffing.ShiftType == StaffedShiftTypes.Workshift ? ShiftStaffingView.WorkshiftKind : ShiftStaffingView.ShiftKind,
				ShiftType = (int)staffing.ShiftType,
				TypeName = StaffedShiftTypeText(staffing.ShiftType),
				ShiftId = staffing.ShiftId,
				ShiftDayId = staffing.ShiftDayId,
				WorkshiftId = staffing.WorkshiftId,
				WorkshiftDayId = staffing.WorkshiftDayId,
				Name = staffing.Name,
				Color = staffing.Color,
				Day = staffing.Day.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture),
				Start = staffing.Start.FormatForDepartment(department, true),
				End = staffing.End.FormatForDepartment(department, true),
				Hours = Math.Round(staffing.Hours, 2),
				Source = (int)staffing.Source,
				SourceName = staffing.Source == ShiftStaffingSources.Manual ? _localizer["StaffingSourceManual"].Value : _localizer["StaffingSourceAutomatic"].Value,
				People = staffing.UserIds().Count,
				SetBy = staffing.Source == ShiftStaffingSources.Manual ? lookups.NameFor(staffing.SetByUserId) : null,
				SetOn = staffing.SetOn.HasValue ? staffing.SetOn.Value.TimeConverter(department).FormatForDepartment(department, true) : null,
				AddedCount = staffing.AddedUserIds().Count,
				RemovedCount = staffing.RemovedUserIds().Count,
				IsOver = staffing.IsOver,
				IsActive = staffing.IsActive
			};
		}

		private object ToStaffingPersonJson(ShiftDayStaffingPerson person, ShiftLookups lookups)
		{
			return new
			{
				UserId = person.UserId,
				Name = lookups.NameFor(person.UserId),
				GroupId = person.DepartmentGroupId,
				GroupName = lookups.GroupNameFor(person.DepartmentGroupId),
				UnitId = person.UnitId,
				Source = person.RosterSource.HasValue ? RosterSourceText(person.RosterSource.Value) : null
			};
		}

		private string StaffedShiftTypeText(StaffedShiftTypes type)
		{
			switch (type)
			{
				case StaffedShiftTypes.Signup: return _localizer["SignupType"].Value;
				case StaffedShiftTypes.Workshift: return _localizer["StaffingTypeStaticShift"].Value;
				default: return _localizer["AssignedType"].Value;
			}
		}

		private string RosterSourceText(ShiftRosterSources source)
		{
			switch (source)
			{
				case ShiftRosterSources.Signup: return _localizer["SourceSignup"].Value;
				case ShiftRosterSources.SupervisorAssigned: return _localizer["SourceSupervisorAssigned"].Value;
				case ShiftRosterSources.Trade: return _localizer["StaffingSourceTrade"].Value;
				default: return _localizer["SourceAssigned"].Value;
			}
		}

		/// <summary>A static shift's days; the department list carries them when the by-id read does not.</summary>
		private async Task<List<WorkshiftDay>> LoadWorkshiftDaysAsync(Workshift workshift)
		{
			if (workshift.Days != null && workshift.Days.Any())
				return workshift.Days.Where(x => x != null).OrderBy(x => x.Day).ToList();

			var listed = (await _workshiftsService.GetAllWorkshiftsByDepartmentAsync(DepartmentId) ?? new List<Workshift>())
				.FirstOrDefault(x => x != null && x.WorkshiftId == workshift.WorkshiftId);

			return (listed?.Days ?? new List<WorkshiftDay>()).Where(x => x != null).OrderBy(x => x.Day).ToList();
		}

		/// <summary>The static shift day on a department-local date (static shift days are stored in UTC).</summary>
		private async Task<WorkshiftDay> FindWorkshiftDayAsync(Workshift workshift, DateTime date)
		{
			var department = await _departmentService.GetDepartmentByIdAsync(DepartmentId, false);

			return (await LoadWorkshiftDaysAsync(workshift)).FirstOrDefault(x => LocalWorkshiftDate(x, department) == date.Date);
		}

		private static DateTime LocalWorkshiftDate(WorkshiftDay day, Department department)
		{
			return (department != null ? day.Day.TimeConverter(department) : day.Day).Date;
		}

		/// <summary>The static shift staffing pickers: unitPersonnel_{unitId} holds the people crewing that unit.</summary>
		private static List<ShiftDayStaffingPerson> ReadUnitPersonnel(IFormCollection form)
		{
			var personnel = new List<ShiftDayStaffingPerson>();

			foreach (var key in form.Keys.Where(x => x.StartsWith("unitPersonnel_", StringComparison.OrdinalIgnoreCase)).ToList())
			{
				if (!int.TryParse(key.Substring("unitPersonnel_".Length), out var unitId) || unitId <= 0)
					continue;

				foreach (var userId in SplitValues(form[key]))
				{
					if (!personnel.Any(x => SameUser(x.UserId, userId) && x.UnitId == unitId))
						personnel.Add(new ShiftDayStaffingPerson { UserId = userId, UnitId = unitId });
				}
			}

			return personnel;
		}

		#endregion Shift staffing

		#region Async Calls

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetShiftCalendarItems(string start = null, string end = null)
		{
			var lookups = await GetLookupsAsync(includeScope: false);
			GetCalendarRange(start, end, lookups.LocalNow.Date, out var startDate, out var endDate);

			// One load for the whole range instead of several queries per day of every shift.
			var schedules = await _shiftsService.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, startDate, endDate) ?? new List<ShiftDaySchedule>();
			var calendarItems = schedules.Where(x => x?.Shift != null && x.Day != null).Select(x => ToCalendarItem(x, lookups)).ToList();

			var workshifts = await _workshiftsService.GetAllWorkshiftsByDepartmentAsync(DepartmentId);

			if (workshifts != null && workshifts.Any())
			{
				var department = lookups.Department ?? await _departmentService.GetDepartmentByIdAsync(DepartmentId);

				foreach (var workshift in workshifts)
				{
					if (workshift.DeletedOn == null)
					{
						if (workshift.Days != null && workshift.Days.Any())
						{
							foreach (var day in workshift.Days)
							{
								var item = new ShiftCalendarItemJson();
								item.Color = workshift.Color;
								item.Title = workshift.Name;
								item.Description = workshift.Name;
								item.SignupType = 2;
								item.WorkshiftId = workshift.WorkshiftId;
								item.WorkshiftDayId = day.WorkshiftDayId;
								item.Start = day.Day.TimeConverter(department).SetToMidnight();
								item.End = day.Day.TimeConverter(department).SetToEndOfDay();

								calendarItems.Add(item);
							}
						}
					}
				}
			}

			return Json(calendarItems);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetShiftCalendarItemsForShift(int shiftId, string start = null, string end = null)
		{
			if (shiftId <= 0)
				return Json(new List<ShiftCalendarItemJson>());

			var lookups = await GetLookupsAsync(includeScope: false);
			GetCalendarRange(start, end, lookups.LocalNow.Date, out var startDate, out var endDate);

			// Only this department's shifts are loaded, so another department's shift id simply returns nothing.
			var schedules = await _shiftsService.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, startDate, endDate, shiftId) ?? new List<ShiftDaySchedule>();

			return Json(schedules.Where(x => x?.Shift != null && x.Day != null).Select(x => ToCalendarItem(x, lookups)).ToList());
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetShiftCalendarItemTypes()
		{
			var itemsJson = new List<CalendarItemTypeJson>();
			var shifts = await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>();

			foreach (var shift in shifts.Where(x => x != null))
			{
				// A shift saved without a colour has none to show.
				if (!String.IsNullOrWhiteSpace(shift.Color) && !shift.Color.Equals("#FFFFFF", StringComparison.InvariantCultureIgnoreCase))
				{
					var item = new CalendarItemTypeJson();
					item.CalendarItemTypeId = shift.ShiftId.ToString();
					item.Name = shift.Name;
					item.Color = shift.Color;

					itemsJson.Add(item);
				}
			}

			return Json(itemsJson);
		}

		/// <summary>
		/// The people placed on a shift, for the personnel pickers: groupId &gt; 0 the people in that group, 0 the people
		/// with no group, none everyone. Without a day it is the standing roster; with a day (MM/dd/yyyy) it is who is on
		/// duty that day, so a supervisor's single-day changes are what the staffing page starts from.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetPersonnelForShift(int shiftId, int? groupId, string day = null)
		{
			var usersJson = new List<UserJson>();
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);

			if (shift == null || shift.DepartmentId != DepartmentId)
				return Json(usersJson);

			var names = await GetNamesAsync();
			// SM2 VS9: without a day, the standing roster in effect today (rows are effective-dated).
			var placements = Resgrid.Model.Roster.StandingRoster.Current(shift.Personnel, await _departmentService.GetDepartmentByIdAsync(DepartmentId, false))
				.Select(x => (x.UserId, x.GroupId))
				.ToList();

			if (TryParseShiftDate(day, out var date))
			{
				var shiftDay = FindDay(shift, date);
				var schedule = shiftDay != null ? await _shiftsService.GetShiftDayScheduleAsync(shiftDay.ShiftDayId) : null;

				if (schedule != null)
					placements = schedule.Roster.Where(x => x.IsOnDuty()).Select(x => (x.UserId, x.DepartmentGroupId)).ToList();
			}

			foreach (var (userId, placedGroupId) in placements)
			{
				var include = !groupId.HasValue ||
				              (groupId.Value > 0 && placedGroupId == groupId.Value) ||
				              (groupId.Value == 0 && !placedGroupId.HasValue);

				if (include && !usersJson.Any(x => SameUser(x.UserId, userId)))
					usersJson.Add(new UserJson { UserId = userId, Name = NameFor(names, userId) });
			}

			return Json(usersJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetShiftGroups(int shiftId)
		{
			var groups = new List<dynamic>();
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);

			if (shift != null && shift.Groups != null)
			{
				if (shift.DepartmentId != DepartmentId)
					return Unauthorized();

				var scope = await GetScopeAsync();
				var departmentGroups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>();

				foreach (var group in shift.Groups.Where(x => x != null))
				{
					// The group row can be missing (deleted group), so fall back to the department's list.
					var name = group.DepartmentGroup?.Name ?? departmentGroups.FirstOrDefault(x => x.DepartmentGroupId == group.DepartmentGroupId)?.Name ?? "";

					groups.Add(new
					{
						Id = group.DepartmentGroupId,
						Name = name,
						CanManage = scope.CanManageGroup(group.DepartmentGroupId)
					});
				}
			}

			return Json(groups);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetShiftDays(int shiftId)
		{
			var days = new List<dynamic>();
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);

			if (shift != null && shift.Days != null)
			{
				if (shift.DepartmentId != DepartmentId)
					return Unauthorized();

				var localNow = DateTime.UtcNow.TimeConverter(await _departmentService.GetDepartmentByIdAsync(DepartmentId, false));

				foreach (var day in shift.Days.Where(x => x != null))
				{
					days.Add(new
					{
						Processed = day.Processed.GetValueOrDefault(),
						// Running or over: Edit Shift Days keeps it on save, so it does not count as an upcoming day there (SF-03).
						Started = ShiftDayEditGuard.HasStarted(shift, day, localNow),
						// The date pickers read mm/dd/yyyy; the server culture's short date (24.09.2026) broke them.
						Day = day.Day.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture)
					});
				}
			}

			return Json(days);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetShiftJson(int shiftId)
		{
			var shift = await _shiftsService.GetShiftByIdAsync(shiftId);

			if (shift == null)
				return NotFound();

			// Returning null from an IActionResult action throws in MVC, so this branch used to
			// surface as a 500 rather than a denial.
			if (shift.DepartmentId != DepartmentId)
				return Unauthorized();

			shift = await _shiftsService.PopulateShiftData(shift, true, true, true, true, true);

			var shiftJson = JsonConvert.SerializeObject(shift);

			return Content(shiftJson, "application/json");
		}

		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetShiftsForDepartmentJson()
		{
			var shiftsJson = new List<dynamic>();
			var shifts = await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId);

			if (shifts != null && shifts.Any())
			{
				foreach (var shift in shifts)
				{
					shiftsJson.Add(new
					{
						Id = shift.ShiftId,
						Name = shift.Name
					});
				}
			}

			return Json(shiftsJson);
		}

		/// <summary>
		/// People the owner of a signup can ask to take it: not on that day's roster, and holding the roles of the slot's
		/// group that the owner holds.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetPersonnelNotOnShiftDay(int shiftSignupId, int shiftDayId)
		{
			var usersJson = new List<UserJson>();
			var signup = await _shiftsService.GetShiftSignupByIdAsync(shiftSignupId);

			if (signup == null)
				return Json(usersJson);

			var schedule = await _shiftsService.GetShiftDayScheduleAsync(shiftDayId);

			if (schedule?.Shift == null || schedule.Shift.DepartmentId != DepartmentId || schedule.Shift.ShiftId != signup.ShiftId)
				return Json(usersJson);

			// The resolved roster, so standing-roster people and anyone traded onto the day are left out too.
			var onDay = new HashSet<string>(schedule.Roster.Select(x => x.UserId), StringComparer.OrdinalIgnoreCase);
			var roles = await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(DepartmentId) ?? new Dictionary<string, List<PersonnelRole>>();
			var rolesByUser = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

			foreach (var pair in roles.Where(x => x.Key != null))
				rolesByUser[pair.Key] = (pair.Value ?? new List<PersonnelRole>()).Where(x => x != null).Select(x => x.PersonnelRoleId).ToList();

			var requiredRoleIds = new List<int>();
			var signupGroup = schedule.Shift.Groups?.FirstOrDefault(x => x != null && x.DepartmentGroupId == signup.DepartmentGroupId);

			if (signupGroup?.Roles != null && rolesByUser.TryGetValue(signup.UserId, out var ownerRoles))
				requiredRoleIds = signupGroup.Roles.Where(x => x != null && ownerRoles.Contains(x.PersonnelRoleId)).Select(x => x.PersonnelRoleId).Distinct().ToList();

			var names = await GetNamesAsync();
			var selectable = new HashSet<string>((await _departmentService.GetSelectablePersonnelNamesAsync(DepartmentId) ?? new List<PersonName>()).Select(x => x.UserId), StringComparer.OrdinalIgnoreCase);
			var members = await _departmentService.GetAllMembersForDepartmentAsync(DepartmentId) ?? new List<DepartmentMember>();

			foreach (var member in members.Where(x => x != null && !x.IsDeleted && !String.IsNullOrWhiteSpace(x.UserId)))
			{
				if (!selectable.Contains(member.UserId) || onDay.Contains(member.UserId) || SameUser(member.UserId, signup.UserId) ||
				    usersJson.Any(x => SameUser(x.UserId, member.UserId)))
					continue;

				var memberRoles = rolesByUser.TryGetValue(member.UserId, out var held) ? held : new List<int>();

				if (requiredRoleIds.All(memberRoles.Contains))
					usersJson.Add(new UserJson { UserId = member.UserId, Name = NameFor(names, member.UserId) });
			}

			return Json(usersJson.OrderBy(x => x.Name).ToList());
		}

		/// <summary>
		/// The caller's own upcoming, approved signups they can offer back when answering a trade request, leaving out the
		/// day being traded.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> GetShiftDaysUserIsOn(int shiftTradeId)
		{
			var shiftDayJson = new List<ShiftDayJson>();
			var trade = await _shiftsService.GetShiftTradeByIdAsync(shiftTradeId);

			if (trade?.SourceShiftSignup == null || CheckTradeParticipant(trade) != null)
				return Json(shiftDayJson);

			var department = await _departmentService.GetDepartmentByIdAsync(DepartmentId, false);
			var localNow = department != null ? DateTime.UtcNow.TimeConverter(department) : DateTime.UtcNow;
			var tradeDay = trade.SourceShiftSignup.ShiftDay.Date;

			var signups = await _shiftsService.GetShiftSignupsForUserAsync(UserId) ?? new List<ShiftSignup>();

			// GetShiftSignupsForUserAsync also appends other people's days that were traded to the caller; those belong to
			// someone else and cannot be offered.
			foreach (var signup in signups.Where(x => x?.Shift != null && SameUser(x.UserId, UserId) && x.IsActive()).OrderBy(x => x.ShiftDay))
			{
				if (signup.Shift.DepartmentId != DepartmentId || signup.ShiftSignupId == trade.SourceShiftSignupId || signup.ShiftDay.Date == tradeDay)
					continue;

				// A day already traded away, or waiting for a supervisor to approve one, is not the caller's to give.
				if (IsTradeLocked(signup))
					continue;

				var end = ShiftTimeWindow.GetWindow(signup.ShiftDay, signup.Shift).End;
				// A day that had started when the shift's times were edited keeps the window it runs with (SF-18); only a day dated today or
				// within the longest possible shift before it can have one that differs from the shift's current times.
				var signupDay = signup.ShiftDay.Date;
				if (signupDay <= localNow.Date &&
				    signupDay >= localNow.Date.AddDays(-(Resgrid.Model.Roster.ShiftTimes.MaxDurationMinutes / Resgrid.Model.Roster.ShiftTimes.MinutesPerDay) - 1))
				{
					var day = await _shiftsService.GetShiftDayForSignupAsync(signup.ShiftSignupId);
					if (day != null)
						end = Resgrid.Model.Roster.ShiftTimes.OccurrenceLocalWindow(day, signup.Shift, department).End;
				}

				if (end <= localNow)
					continue;

				shiftDayJson.Add(new ShiftDayJson
				{
					ShiftSignupId = signup.ShiftSignupId,
					Title = String.Format(_localizer["ShiftOnDateFormat"].Value, signup.Shift.Name, signup.ShiftDay.ToShortDateString())
				});
			}

			return Json(shiftDayJson);
		}
		#endregion Async Calls

		#region Helpers

		/// <summary>
		/// Posted hours to minutes (blank stays blank; the time model validates the range). A negative value, or one too large for a minute
		/// count, becomes -1 so the time model refuses it as out of range instead of the conversion overflowing.
		/// </summary>
		private static int? LengthMinutes(decimal? hours)
		{
			if (!hours.HasValue)
				return null;

			if (hours.Value < 0m || hours.Value > int.MaxValue / 60m)
				return -1;

			return (int)Math.Round(hours.Value * 60m);
		}

		/// <summary>
		/// The editor's length box: filled only when the end time cannot say it (over 24 hours, or columns that disagree with the text), so
		/// changing the end time of an ordinary shift is not overridden by a stale length.
		/// </summary>
		private static decimal? LengthHoursForEditor(Shift shift)
		{
			var (startMinute, duration) = Resgrid.Model.Roster.ShiftTimes.Resolve(shift);
			var fromText = Resgrid.Model.Roster.ShiftTimes.FromText(shift.StartTime, shift.EndTime, null);
			if (duration <= Resgrid.Model.Roster.ShiftTimes.MinutesPerDay && fromText == (startMinute, duration))
				return null;

			return Math.Round(duration / 60m, 2);
		}

		private string ShiftTimeErrorText(Resgrid.Model.Roster.ShiftTimeErrors error) => error switch
		{
			Resgrid.Model.Roster.ShiftTimeErrors.StartTimeInvalid => _localizer["ShiftTimeStartInvalid"].Value,
			Resgrid.Model.Roster.ShiftTimeErrors.EndTimeInvalid => _localizer["ShiftTimeEndInvalid"].Value,
			_ => _localizer["ShiftTimeLengthOutOfRange"].Value
		};

		/// <summary>An entry's SM1 roster checks as text (SF-21 certification gaps, SF-22 overlaps), in the viewer's language.</summary>
		private List<string> RosterWarnings(ShiftDayRosterEntry entry, ShiftLookups lookups)
		{
			var warnings = new List<string>();

			foreach (var gap in entry.CertificationWarnings ?? new List<Resgrid.Model.Roster.RosterCertificationWarning>())
			{
				var role = lookups.RoleNames.TryGetValue(gap.RoleId, out var roleName) ? roleName : _localizer["UnknownRole"].Value;
				warnings.Add(String.Format(_localizer["RosterCertificationGapFormat"].Value, role, gap.Reason));
			}

			foreach (var conflict in entry.Conflicts ?? new List<Resgrid.Model.Roster.RosterConflict>())
			{
				var key = conflict.Kind switch
				{
					Resgrid.Model.Roster.RosterConflictKinds.Deployment => "RosterConflictDeploymentFormat",
					Resgrid.Model.Roster.RosterConflictKinds.CalendarItem => "RosterConflictCalendarFormat",
					Resgrid.Model.Roster.RosterConflictKinds.TrainingSession => "RosterConflictTrainingFormat",
					_ => "RosterConflictShiftFormat"
				};
				var start = lookups.Department != null ? conflict.StartsOnUtc.TimeConverter(lookups.Department) : conflict.StartsOnUtc;
				var end = lookups.Department != null ? conflict.EndsOnUtc.TimeConverter(lookups.Department) : conflict.EndsOnUtc;
				warnings.Add(String.Format(_localizer[key].Value, conflict.Label ?? conflict.SubjectId, start.ToString("g"), end.ToString("g")));
			}

			return warnings;
		}

		private sealed class ShiftLookups
		{
			public Department Department { get; set; }
			public DateTime LocalNow { get; set; }
			public ShiftManagementScope Scope { get; set; }
			public string UnknownName { get; set; }
			public Dictionary<string, string> Names { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			public Dictionary<int, string> GroupNames { get; } = new Dictionary<int, string>();
			public Dictionary<int, string> RoleNames { get; } = new Dictionary<int, string>();
			public Dictionary<string, List<PersonnelRole>> RolesByUser { get; } = new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase);

			public string NameFor(string userId)
			{
				return userId != null && Names.TryGetValue(userId, out var name) && !String.IsNullOrWhiteSpace(name) ? name : UnknownName;
			}

			public string GroupNameFor(int? groupId)
			{
				return groupId.HasValue && GroupNames.TryGetValue(groupId.Value, out var name) ? name : "";
			}

			public string RoleNamesFor(string userId)
			{
				if (userId == null || !RolesByUser.TryGetValue(userId, out var roles) || roles == null)
					return "";

				return String.Join(", ", roles.Where(x => x != null && !String.IsNullOrWhiteSpace(x.Name)).Select(x => x.Name).Distinct());
			}
		}

		private async Task<ShiftLookups> GetLookupsAsync(bool includeScope = true)
		{
			var lookups = new ShiftLookups { UnknownName = _localizer["UnknownPerson"].Value };

			lookups.Department = await _departmentService.GetDepartmentByIdAsync(DepartmentId, false);
			lookups.LocalNow = lookups.Department != null ? DateTime.UtcNow.TimeConverter(lookups.Department) : DateTime.UtcNow;
			lookups.Scope = includeScope ? await GetScopeAsync() : ShiftManagementScope.None();

			foreach (var name in await _departmentService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
			{
				if (name != null)
					lookups.Names[name.UserId] = name.Name;
			}

			foreach (var group in await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
			{
				if (group != null)
					lookups.GroupNames[group.DepartmentGroupId] = group.Name;
			}

			foreach (var role in await _personnelRolesService.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>())
			{
				if (role != null)
					lookups.RoleNames[role.PersonnelRoleId] = role.Name;
			}

			foreach (var pair in await _personnelRolesService.GetAllRolesForUsersInDepartmentAsync(DepartmentId) ?? new Dictionary<string, List<PersonnelRole>>())
			{
				if (pair.Key != null)
					lookups.RolesByUser[pair.Key] = pair.Value ?? new List<PersonnelRole>();
			}

			return lookups;
		}

		private async Task<Dictionary<string, string>> GetNamesAsync()
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			foreach (var name in await _departmentService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
			{
				if (name != null)
					names[name.UserId] = name.Name;
			}

			return names;
		}

		private string NameFor(Dictionary<string, string> names, string userId)
		{
			return userId != null && names.TryGetValue(userId, out var name) && !String.IsNullOrWhiteSpace(name) ? name : _localizer["UnknownPerson"].Value;
		}

		private async Task<ShiftManagementScope> GetScopeAsync()
		{
			return await _authorizationService.GetShiftManagementScopeAsync(UserId, DepartmentId) ?? ShiftManagementScope.None();
		}

		/// <summary>What the user may decide about shift trades under the department's trade approver settings.</summary>
		private async Task<ShiftTradeAuthority> GetTradeAuthorityAsync(ShiftManagementScope scope = null)
		{
			var roles = await _personnelRolesService.GetRolesForUserAsync(UserId, DepartmentId) ?? new List<PersonnelRole>();

			return new ShiftTradeAuthority
			{
				UserId = UserId,
				Scope = scope ?? await GetScopeAsync(),
				Settings = await _departmentSettingsService.GetShiftTradeApproverSettingsAsync(DepartmentId) ?? ShiftTradeApproverSettings.Default(),
				RoleIds = roles.Select(x => x.PersonnelRoleId).Distinct().ToList()
			};
		}

		private async Task<ShiftDayView> BuildShiftDayViewAsync(ShiftDaySchedule schedule, ShiftLookups lookups)
		{
			var shift = schedule.Shift;
			var day = schedule.Day;
			var scope = lookups.Scope;
			var shiftGroups = (shift.Groups ?? new List<ShiftGroup>()).Where(x => x != null).ToList();

			var model = new ShiftDayView
			{
				ShiftDayId = day.ShiftDayId,
				ShiftId = shift.ShiftId,
				ShiftName = shift.Name,
				Color = shift.Color,
				AssignmentType = shift.AssignmentType,
				RequireApproval = shift.RequireApproval == true,
				Department = lookups.Department,
				Start = day.Start,
				End = day.End,
				IsActive = schedule.IsActive,
				IsOver = lookups.LocalNow >= day.End,
				IsFilled = schedule.IsFilled(),
				OpenSlots = schedule.OpenSlots(),
				CanSupervise = scope.CanSuperviseShift(shift)
			};

			var rows = schedule.Roster
				.OrderBy(x => lookups.NameFor(x.UserId))
				.Select(entry => new ShiftDayRosterRow
				{
					UserId = entry.UserId,
					Name = lookups.NameFor(entry.UserId),
					GroupId = entry.DepartmentGroupId,
					GroupName = lookups.GroupNameFor(entry.DepartmentGroupId),
					Roles = lookups.RoleNamesFor(entry.UserId),
					Source = entry.Source,
					TradedFromName = entry.TradedFromUserId != null ? lookups.NameFor(entry.TradedFromUserId) : null,
					ApprovalPending = entry.ApprovalPending,
					OnLeave = entry.OnLeave,
					IsHiddenMember = entry.IsHiddenMember && scope.CanSuperviseShift(shift),
					Warnings = scope.CanSuperviseShift(shift) || SameUser(entry.UserId, UserId) ? RosterWarnings(entry, lookups) : new List<string>(),
					ShiftSignupId = entry.ShiftSignupId,
					IsYou = SameUser(entry.UserId, UserId),
					CanManage = scope.CanManageShiftGroup(shift, entry.DepartmentGroupId),
					// Your own sign-up, still ahead, that has not been traded (or put up for approval of a trade).
					CanWithdraw = SameUser(entry.UserId, UserId) && entry.Source == ShiftRosterSources.Signup && entry.ShiftSignupId.HasValue &&
					              !model.IsOver && !IsSignupTradeLocked(schedule, entry.ShiftSignupId.Value)
				})
				.ToList();

			var myRows = rows.Where(x => x.IsYou).ToList();
			var allowMultipleGroups = myRows.Any() && await _departmentSettingsService.GetAllowSignupsForMultipleShiftGroupsAsync(DepartmentId);

			foreach (var shiftGroup in shiftGroups.GroupBy(x => x.DepartmentGroupId).Select(x => x.First()))
			{
				var groupId = shiftGroup.DepartmentGroupId;
				var groupView = new ShiftDayGroupView
				{
					DepartmentGroupId = groupId,
					Name = lookups.GroupNames.TryGetValue(groupId, out var groupName) ? groupName : shiftGroup.DepartmentGroup?.Name,
					CanManage = scope.CanManageGroup(groupId),
					Roster = rows.Where(x => x.GroupId == groupId).ToList()
				};

				schedule.Needs.TryGetValue(groupId, out var groupNeeds);

				foreach (var role in (shiftGroup.Roles ?? new List<ShiftGroupRole>()).Where(x => x != null).GroupBy(x => x.PersonnelRoleId))
				{
					var remaining = 0;

					if (groupNeeds != null && groupNeeds.TryGetValue(role.Key, out var needed))
						remaining = Math.Max(needed, 0);

					groupView.Needs.Add(new ShiftDayRoleNeed
					{
						PersonnelRoleId = role.Key,
						RoleName = lookups.RoleNames.TryGetValue(role.Key, out var roleName) ? roleName : role.First().Role?.Name,
						Required = role.Sum(x => Math.Max(x.Required, 0)),
						Optional = role.Sum(x => Math.Max(x.Optional, 0)),
						Remaining = remaining
					});
				}

				groupView.CanSignup = !model.IsOver && !myRows.Any(x => x.GroupId == groupId) && (!myRows.Any() || allowMultipleGroups);
				model.Groups.Add(groupView);
			}

			var slotGroupIds = new HashSet<int>(shiftGroups.Select(x => x.DepartmentGroupId));
			model.OtherRoster = rows.Where(x => !x.GroupId.HasValue || !slotGroupIds.Contains(x.GroupId.Value)).ToList();

			model.CanSignupWithoutGroup = !shiftGroups.Any() && shift.AssignmentType == (int)ShiftAssignmentTypes.Signup && !model.IsOver && !myRows.Any();

			// On approved time off or other leave (D45) is never "on duty", even with a confirmed slot.
			if (myRows.Any(x => !x.ApprovalPending && !x.OnLeave))
			{
				model.MyStatus = ShiftDayUserStatus.OnDuty;
			}
			else if (myRows.Any(x => x.OnLeave))
			{
				model.MyStatus = ShiftDayUserStatus.OnLeave;
			}
			else if (myRows.Any())
			{
				model.MyStatus = ShiftDayUserStatus.Pending;
			}
			else
			{
				// A waitlist row (SM2, Kind 3) is stored denied but is not a removal.
				var removed = schedule.Signups.Where(x => SameUser(x.UserId, UserId) && x.Denied && x.Kind != (int)ShiftSignupKinds.Waitlist)
					.OrderByDescending(x => x.ReviewedOn).FirstOrDefault();

				if (removed != null)
				{
					model.MyStatus = ShiftDayUserStatus.Removed;
					model.MyReviewNote = removed.ReviewNote;
				}
			}

			foreach (var trade in schedule.Trades.Where(x => x?.SourceShiftSignup != null))
			{
				var takerId = !String.IsNullOrWhiteSpace(trade.UserId) ? trade.UserId : trade.TargetShiftSignup?.UserId;
				var status = ShiftTradeStatus.Open;

				if (trade.Denied)
					status = ShiftTradeStatus.Denied;
				else if (trade.ApprovalPending)
					status = ShiftTradeStatus.PendingApproval;
				else if (trade.IsTradeComplete())
					status = ShiftTradeStatus.Complete;

				model.Trades.Add(new ShiftDayTradeRow
				{
					ShiftSignupTradeId = trade.ShiftSignupTradeId,
					FromName = lookups.NameFor(trade.SourceShiftSignup.UserId),
					ToName = takerId != null ? lookups.NameFor(takerId) : null,
					GroupName = lookups.GroupNameFor(trade.SourceShiftSignup.DepartmentGroupId),
					SwapBackDay = trade.TargetShiftSignup?.ShiftDay,
					Note = trade.Note,
					ReviewNote = trade.ReviewNote,
					Status = status,
					CanReview = status == ShiftTradeStatus.PendingApproval && trade.SourceShiftSignup.ShiftId == shift.ShiftId &&
					            scope.CanManageShiftGroup(shift, trade.SourceShiftSignup.DepartmentGroupId)
				});
			}

			if (model.CanSupervise && !model.IsOver)
			{
				foreach (var group in shiftGroups.Where(x => scope.CanManageGroup(x.DepartmentGroupId)).GroupBy(x => x.DepartmentGroupId).Select(x => x.First()))
					model.AddGroupOptions.Add(new ShiftDayOption { Value = group.DepartmentGroupId.ToString(), Text = lookups.GroupNameFor(group.DepartmentGroupId) });

				// A slot with no group belongs to the whole shift.
				if (scope.CanManageShift(shift))
					model.AddGroupOptions.Add(new ShiftDayOption { Value = "0", Text = _localizer["NoGroup"].Value });

				var onDay = new HashSet<string>(schedule.Roster.Select(x => x.UserId), StringComparer.OrdinalIgnoreCase);
				var selectable = new HashSet<string>((await _departmentService.GetSelectablePersonnelNamesAsync(DepartmentId) ?? new List<PersonName>()).Select(x => x.UserId), StringComparer.OrdinalIgnoreCase);
				var members = await _departmentService.GetAllMembersForDepartmentAsync(DepartmentId) ?? new List<DepartmentMember>();

				// Member rows carry the stored user id; the name list upper-cases it.
				model.AddPersonnelOptions = members
					.Where(x => x != null && !x.IsDeleted && !String.IsNullOrWhiteSpace(x.UserId) && selectable.Contains(x.UserId) && !onDay.Contains(x.UserId))
					.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase)
					.Select(x => new ShiftDayOption { Value = x.First().UserId, Text = lookups.NameFor(x.Key) })
					.OrderBy(x => x.Text)
					.ToList();
			}

			return model;
		}

		private static bool IsSignupTradeLocked(ShiftDaySchedule schedule, int shiftSignupId)
		{
			return schedule.Trades.Any(x => x != null && (x.SourceShiftSignupId == shiftSignupId || x.TargetShiftSignupId == shiftSignupId) &&
			                                (x.IsTradeComplete() || (x.ApprovalPending && !x.Denied)));
		}

		/// <summary>
		/// A signup whose trade took effect, or is waiting for a supervisor to approve one, now belongs to (or is about to
		/// belong to) someone else: deleting it would silently take the day from them.
		/// </summary>
		private static bool IsTradeLocked(ShiftSignup signup)
		{
			return signup?.Trade != null && (signup.Trade.IsTradeComplete() || (signup.Trade.ApprovalPending && !signup.Trade.Denied));
		}

		/// <summary>
		/// Loads a signup for a withdraw or decline and checks it is in the department and the caller may delete it. A
		/// missing signup comes back as (null, null) so the caller just returns to its page.
		/// </summary>
		private async Task<(ShiftSignup Signup, IActionResult Denied)> GetDeletableSignupAsync(int shiftSignupId)
		{
			var signup = await _shiftsService.GetShiftSignupByIdAsync(shiftSignupId);

			if (signup == null)
				return (null, null);

			var shift = await _shiftsService.GetShiftByIdAsync(signup.ShiftId);

			if (shift == null)
				return (null, null);

			if (shift.DepartmentId != DepartmentId)
				return (null, Unauthorized());

			if (!await _authorizationService.CanUserDeleteShiftSignupAsync(UserId, DepartmentId, shiftSignupId))
				return (null, Unauthorized());

			signup.Shift = shift;

			return (signup, null);
		}

		private async Task DeleteSignupUnlessTradedAsync(ShiftSignup signup, CancellationToken cancellationToken)
		{
			if (IsTradeLocked(signup))
			{
				SetMessage(_localizer["SignupTradeLocked"], "danger");
				return;
			}

			await _shiftsService.DeleteShiftSignupAsync(signup, cancellationToken);
			SetMessage(_localizer["SignupWithdrawn"]);
		}

		private async Task<(ShiftDay Day, Shift Shift)> GetShiftDayWithShiftAsync(int shiftDayId)
		{
			var day = await _shiftsService.GetShiftDayByIdAsync(shiftDayId);

			if (day == null)
				return (null, null);

			// The day's multi-mapped Shift can come back null and has no groups; load the full shift for the checks.
			var shift = await _shiftsService.GetShiftByIdAsync(day.ShiftId);

			return (day, shift);
		}

		/// <summary>The trade is in this department and the caller is one of the people it was offered to.</summary>
		private IActionResult CheckTradeParticipant(ShiftSignupTrade trade)
		{
			if (trade?.SourceShiftSignup?.Shift == null || trade.SourceShiftSignup.Shift.DepartmentId != DepartmentId)
				return Unauthorized();

			if (trade.Users == null || !trade.Users.Any(x => x != null && SameUser(x.UserId, UserId)))
				return Unauthorized();

			return null;
		}

		// Finishing a trade is picking which offer to accept: an approver for the slot may (as the v4 FinishShiftTrade does),
		// and so may the source signup owner when the department lets requesters decide. GetShiftTradeByIdAsync loads the
		// source signup; the fallback covers a trade loaded without it. The full shift (with its groups) is what a group
		// admin's approval is checked against.
		private async Task<(bool Allowed, bool AsApprover)> CanUserFinishTradeAsync(ShiftSignupTrade trade)
		{
			if (trade == null)
				return (false, false);

			var sourceSignup = trade.SourceShiftSignup ?? (trade.SourceShiftSignupId.HasValue ? await _shiftsService.GetShiftSignupByIdAsync(trade.SourceShiftSignupId.Value) : null);

			if (sourceSignup == null)
				return (false, false);

			var sourceShift = await _shiftsService.GetShiftByIdAsync(sourceSignup.ShiftId) ?? sourceSignup.Shift;

			if (sourceShift == null || sourceShift.DepartmentId != DepartmentId)
				return (false, false);

			var authority = await GetTradeAuthorityAsync();

			if (authority.IsApprover(sourceShift, sourceSignup.DepartmentGroupId))
				return (true, true);

			// A department can leave the choice to its approvers; the requester then cannot pick either.
			return (authority.Settings?.Requester == true && SameUser(sourceSignup.UserId, UserId), false);
		}

		private async Task<ProcessTradeView> BuildProcessTradeViewAsync(ShiftSignupTrade trade)
		{
			var lookups = await GetLookupsAsync(includeScope: false);
			var source = trade.SourceShiftSignup;
			var shift = source.Shift;
			var window = ShiftTimeWindow.GetWindow(source.ShiftDay, shift);

			return new ProcessTradeView
			{
				Trade = trade,
				RequesterName = lookups.NameFor(source.UserId),
				GroupName = lookups.GroupNameFor(source.DepartmentGroupId),
				Start = window.Start,
				End = window.End,
				Department = lookups.Department
			};
		}

		private async Task<FinishTradeView> BuildFinishTradeViewAsync(ShiftSignupTrade trade)
		{
			var names = await GetNamesAsync();
			var shiftNames = new Dictionary<int, string>();
			var acceptedUserId = !String.IsNullOrWhiteSpace(trade.UserId) ? trade.UserId : trade.TargetShiftSignup?.UserId;

			var model = new FinishTradeView
			{
				Trade = trade,
				CanPick = !trade.HasSelection() || trade.Denied,
				AcceptedName = acceptedUserId != null ? NameFor(names, acceptedUserId) : null
			};

			foreach (var user in (trade.Users ?? new List<ShiftSignupTradeUser>()).Where(x => x != null))
			{
				var offer = new FinishTradeOffer
				{
					UserId = user.UserId,
					Name = NameFor(names, user.UserId),
					Offered = user.Offered,
					Declined = user.Declined,
					Reason = user.Reason
				};

				foreach (var offered in (user.Shifts ?? new List<ShiftSignupTradeUserShift>()).Where(x => x?.ShiftSignupId != null))
				{
					var signup = await _shiftsService.GetShiftSignupByIdAsync(offered.ShiftSignupId.Value);

					if (signup == null || !signup.IsActive())
						continue;

					if (!shiftNames.TryGetValue(signup.ShiftId, out var shiftName))
					{
						shiftName = (await _shiftsService.GetShiftByIdAsync(signup.ShiftId))?.Name ?? "";
						shiftNames[signup.ShiftId] = shiftName;
					}

					offer.Shifts.Add(new FinishTradeOfferedShift { ShiftSignupId = signup.ShiftSignupId, ShiftName = shiftName, Day = signup.ShiftDay });
				}

				model.Offers.Add(offer);
			}

			return model;
		}

		private async Task<(List<ShiftSignup> Signups, List<ShiftSignupTrade> Trades)> GetPendingApprovalsAsync(ShiftManagementScope scope, List<Shift> shifts,
			ShiftTradeAuthority authority)
		{
			// Full shifts (with groups) so a slot with no group can be checked against the whole shift.
			var shiftsById = (shifts ?? new List<Shift>()).Where(x => x != null).GroupBy(x => x.ShiftId).ToDictionary(x => x.Key, x => x.First());
			var signups = new List<ShiftSignup>();
			var trades = new List<ShiftSignupTrade>();

			foreach (var signup in await _shiftsService.GetPendingShiftSignupsAsync(DepartmentId) ?? new List<ShiftSignup>())
			{
				if (signup == null || !shiftsById.TryGetValue(signup.ShiftId, out var shift) || !scope.CanManageShiftGroup(shift, signup.DepartmentGroupId))
					continue;

				signup.Shift = shift;
				signups.Add(signup);
			}

			foreach (var trade in await _shiftsService.GetPendingTradesAsync(DepartmentId) ?? new List<ShiftSignupTrade>())
			{
				var source = trade?.SourceShiftSignup;

				// Static shift day trades never wait for approval; they have no source signup to show here.
				if (source == null || !shiftsById.TryGetValue(source.ShiftId, out var shift) || !authority.IsApprover(shift, source.DepartmentGroupId))
					continue;

				source.Shift = shift;
				trades.Add(trade);
			}

			return (signups, trades);
		}

		private IActionResult ReturnAfterReview(int? shiftDayId)
		{
			if (shiftDayId.HasValue && shiftDayId.Value > 0)
				return RedirectToAction("ViewShift", new { shiftDayId = shiftDayId.Value });

			return RedirectToAction("Approvals");
		}

		private ShiftCalendarItemJson ToCalendarItem(ShiftDaySchedule schedule, ShiftLookups lookups)
		{
			var shift = schedule.Shift;
			var day = schedule.Day;

			var item = new ShiftCalendarItemJson
			{
				CalendarItemId = day.ShiftDayId,
				Title = shift.Name,
				Description = shift.Name,
				Color = shift.Color,
				// The day's own window: a night shift ends the next morning.
				Start = DateTime.SpecifyKind(day.Start, DateTimeKind.Unspecified),
				End = DateTime.SpecifyKind(day.End, DateTimeKind.Unspecified),
				IsAllDay = ShiftTimeWindow.TryParseTimeOfDay(shift.StartTime) == null && ShiftTimeWindow.TryParseTimeOfDay(shift.EndTime) == null &&
				           !(shift.Hours > 0),
				ItemType = shift.ShiftId, // The Color in the calendar
				SignupType = shift.AssignmentType,
				ShiftId = shift.ShiftId,
				Filled = schedule.IsFilled(),
				// Pending counts, so the caller is not offered the day again.
				UserSignedUp = schedule.Roster.Any(x => SameUser(x.UserId, UserId))
			};

			foreach (var groupNeeds in schedule.Needs)
			{
				if (!lookups.GroupNames.TryGetValue(groupNeeds.Key, out var groupName))
					continue;

				var group = new ShiftGroupNeeds { ShiftGroupId = groupNeeds.Key, Name = groupName };

				foreach (var roleNeed in groupNeeds.Value)
				{
					if (lookups.RoleNames.TryGetValue(roleNeed.Key, out var roleName))
						group.Needs.Add(new ShiftGroupNeedRole { RoleId = roleNeed.Key, Name = roleName, Needed = Math.Max(roleNeed.Value, 0) });
				}

				item.Groups.Add(group);
			}

			// Who is actually working the day: standing roster, signups and trades, not pending approvals.
			foreach (var entry in schedule.Roster.Where(x => x.IsOnDuty()))
			{
				if (item.Users.Any(x => SameUser(x.UserId, entry.UserId)) || !lookups.Names.TryGetValue(entry.UserId, out var name))
					continue;

				item.Users.Add(new ShiftUser { UserId = entry.UserId, Name = name, IsYouOnShift = SameUser(entry.UserId, UserId) });
			}

			return item;
		}

		private static void GetCalendarRange(string start, string end, DateTime today, out DateTime startDate, out DateTime endDate)
		{
			var hasStart = TryParseCalendarDate(start, out var requestedStart);
			var hasEnd = TryParseCalendarDate(end, out var requestedEnd);

			if (hasStart && hasEnd && requestedEnd >= requestedStart)
			{
				startDate = requestedStart;
				endDate = requestedEnd;
			}
			else if (hasStart)
			{
				startDate = requestedStart;
				endDate = requestedStart.AddDays(CalendarDaysBack + CalendarDaysAhead);
			}
			else
			{
				startDate = today.AddDays(-CalendarDaysBack);
				endDate = today.AddDays(CalendarDaysAhead);
			}

			if ((endDate - startDate).TotalDays > MaxCalendarRangeDays)
				endDate = startDate.AddDays(MaxCalendarRangeDays);
		}

		private static bool TryParseCalendarDate(string value, out DateTime date)
		{
			date = default(DateTime);

			if (String.IsNullOrWhiteSpace(value))
				return false;

			var trimmed = value.Trim();

			// FullCalendar sends ISO 8601 with the browser's offset (2026-09-01T00:00:00-07:00); the date as the browser
			// sees it is the one that matters.
			if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var offset))
			{
				date = offset.DateTime.Date;
				return true;
			}

			// An unencoded '+' in the offset arrives as a space; the date part alone is enough.
			if (trimmed.Length >= 10 && DateTime.TryParseExact(trimmed.Substring(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var datePart))
			{
				date = datePart.Date;
				return true;
			}

			return false;
		}

		private static bool TryParseShiftDate(string value, out DateTime date)
		{
			date = default(DateTime);

			if (String.IsNullOrWhiteSpace(value))
				return false;

			if (!DateTime.TryParseExact(value.Trim(), ShiftDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out date))
				return false;

			date = date.Date;
			return true;
		}

		private static ShiftDay FindDay(Shift shift, DateTime date)
		{
			var day = shift?.Days?.FirstOrDefault(x => x != null && x.Day.Date == date.Date);

			if (day != null)
				day.Shift = shift;

			return day;
		}

		/// <summary>
		/// The groups and role requirements of the shift-group editor. Each group row posts groupSelection_{n}, and each
		/// of its roles posts roleSelection_{n}_{suffix} with its count in groupRole_{n}_{suffix}.
		/// </summary>
		private static List<ShiftGroup> ReadShiftGroups(IFormCollection form, ICollection<ShiftGroup> existingGroups)
		{
			var groups = new List<ShiftGroup>();

			foreach (var key in form.Keys.Where(x => x.StartsWith("groupSelection_", StringComparison.OrdinalIgnoreCase)).ToList())
			{
				var index = key.Substring("groupSelection_".Length);

				if (!int.TryParse(form[key], out var departmentGroupId) || departmentGroupId <= 0)
					continue;

				var group = groups.FirstOrDefault(x => x.DepartmentGroupId == departmentGroupId);

				if (group == null)
				{
					group = new ShiftGroup { DepartmentGroupId = departmentGroupId, Roles = new Collection<ShiftGroupRole>() };

					var existing = existingGroups?.FirstOrDefault(x => x != null && x.DepartmentGroupId == departmentGroupId);

					if (existing != null)
						group.ShiftGroupId = existing.ShiftGroupId;

					groups.Add(group);
				}

				var rolePrefix = "roleSelection_" + index + "_";

				foreach (var roleKey in form.Keys.Where(x => x.StartsWith(rolePrefix, StringComparison.OrdinalIgnoreCase)).ToList())
				{
					if (!int.TryParse(form[roleKey], out var roleId) || roleId <= 0)
						continue;

					// Each role's count sits beside it under the same suffix. Reading the first count on the group gave
					// every role in it the same number.
					var suffix = roleKey.Substring(rolePrefix.Length);
					var count = int.TryParse(form["groupRole_" + index + "_" + suffix], out var parsed) ? parsed : 1;

					if (count <= 0)
						continue;

					var role = group.Roles.FirstOrDefault(x => x.PersonnelRoleId == roleId);

					if (role != null)
						role.Required += count;
					else
						group.Roles.Add(new ShiftGroupRole { PersonnelRoleId = roleId, Required = count });
				}
			}

			return groups;
		}

		/// <summary>
		/// The personnel pickers: shiftPersonnel holds people with no group, groupPersonnel_{departmentGroupId} the people
		/// for that group. Someone picked twice keeps their first placement.
		/// </summary>
		private static List<ShiftPerson> ReadPersonnel(IFormCollection form)
		{
			var personnel = new List<ShiftPerson>();

			foreach (var userId in SplitValues(form["shiftPersonnel"]))
			{
				if (!personnel.Any(x => SameUser(x.UserId, userId)))
					personnel.Add(new ShiftPerson { UserId = userId });
			}

			foreach (var key in form.Keys.Where(x => x.StartsWith("groupPersonnel_", StringComparison.OrdinalIgnoreCase)).ToList())
			{
				if (!int.TryParse(key.Substring("groupPersonnel_".Length), out var groupId) || groupId <= 0)
					continue;

				foreach (var userId in SplitValues(form[key]))
				{
					if (!personnel.Any(x => SameUser(x.UserId, userId) && x.GroupId == groupId))
						personnel.Add(new ShiftPerson { UserId = userId, GroupId = groupId });
				}
			}

			return personnel;
		}

		private static List<string> SplitValues(StringValues values)
		{
			return values
				.SelectMany(x => (x ?? "").Split(','))
				.Select(x => x.Trim())
				.Where(x => x.Length > 0)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();
		}

		private async Task SetNewShiftScopeAsync(NewShiftView model, ShiftManagementScope scope)
		{
			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>();

			// D21: a sign-up-only creator may put any of the department's groups on a sign-up shift.
			model.SignupShiftsOnly = scope.SignupShiftsOnly;
			model.CanManageAllGroups = scope.AllGroups || scope.SignupShiftsOnly;
			model.ManageableGroupIds = model.CanManageAllGroups ? new List<int>() : scope.GroupIds.ToList();
			model.Groups = model.CanManageAllGroups ? groups : groups.Where(x => x != null && scope.GroupIds.Contains(x.DepartmentGroupId)).ToList();
		}

		/// <summary>The assignment types the New Shift form offers: sign-up only for a sign-up-only creator (D21).</summary>
		private static Microsoft.AspNetCore.Mvc.Rendering.SelectList AssignmentTypeChoices(NewShiftView model)
		{
			if (!model.SignupShiftsOnly)
				return model.AssignmentType.ToSelectList();

			var signup = ShiftAssignmentTypes.Signup.ToSelectList().Where(x => x.Text == ShiftAssignmentTypes.Signup.ToString()).ToList();
			return new Microsoft.AspNetCore.Mvc.Rendering.SelectList(signup, "Value", "Text", signup.FirstOrDefault()?.Value);
		}

		private async Task SetEditShiftScopeAsync(EditShiftView model, ShiftManagementScope scope)
		{
			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>();

			SetScope(model, scope);
			model.Groups = scope.AllGroups ? groups : groups.Where(x => x != null && scope.GroupIds.Contains(x.DepartmentGroupId)).ToList();
		}

		private static void SetScope(EditShiftView model, ShiftManagementScope scope)
		{
			model.CanManageAllGroups = scope.AllGroups;
			model.ManageableGroupIds = scope.AllGroups ? new List<int>() : scope.GroupIds.ToList();
		}

		private string ErrorText(ShiftActionErrors error)
		{
			return _localizer["ShiftError" + error].Value;
		}

		private void SetError(ShiftActionErrors error)
		{
			SetMessage(ErrorText(error), "danger");
		}

		/// <summary>
		/// Shift-driven staffing's per-shift checkbox (shifts plan §13.4): shown to department admins when Staffing Automation covers
		/// chosen shifts only, ticked when it covers <paramref name="shiftId"/>.
		/// </summary>
		private async Task<(bool Show, bool Covered)> GetStaffingAutomationChoiceAsync(int shiftId)
		{
			if (User == null || !User.HasClaim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update))
				return (false, false);

			var config = await _departmentSettingsService.GetShiftStaffingAutomationConfigAsync(DepartmentId, true);
			if (config == null || !config.SelectedShiftsOnly)
				return (false, false);

			return (true, shiftId > 0 && config.ShiftIds != null && config.ShiftIds.Contains(shiftId));
		}

		/// <summary>Saves the per-shift checkbox when the page showed it (a posted value alone never changes the setting).</summary>
		private async Task SaveStaffingAutomationChoiceAsync(int shiftId, bool shown, bool covered, CancellationToken cancellationToken)
		{
			if (!shown || shiftId <= 0)
				return;

			var choice = await GetStaffingAutomationChoiceAsync(shiftId);
			if (!choice.Show || choice.Covered == covered)
				return;

			// Applied to the stored setting under the department lock, so two shifts (or this one and the settings page) changed at once
			// both keep.
			await _departmentSettingsService.UpdateShiftStaffingAutomationConfigAsync(DepartmentId,
				(config, revision) => config.SelectedShiftsOnly && config.SetShiftCovered(shiftId, covered) ? config : null, cancellationToken);
		}

		private void SetMessage(string message, string type = "success")
		{
			TempData[MessageKey] = message;
			TempData[MessageTypeKey] = type;
		}

		/// <summary>The reason posted from the labor rule check page (absent on a first post).</summary>
		private string LaborRuleReason() =>
			Request != null && Request.HasFormContentType ? Request.Form[LaborRuleFormat.ReasonField].ToString() : null;

		/// <summary>The labor rule gate of completing <paramref name="trade"/>: whoever receives a day, in place of the day they give.</summary>
		private async Task<LaborRuleGate> LaborRuleTradeGateAsync(ShiftSignupTrade trade, string takerUserId, int? targetShiftSignupId, CancellationToken cancellationToken)
		{
			var inputs = await _laborRulesService.BuildTradeInputsAsync(trade, takerUserId, targetShiftSignupId, cancellationToken);
			return inputs == null || inputs.Count == 0 ? LaborRuleGate.Open : await _laborRulesService.GateAsync(inputs, UserId, LaborRuleReason(), cancellationToken) ?? LaborRuleGate.Open;
		}

		/// <summary>The labor rule check page: the findings and, unless blocked, a reason box that posts <paramref name="action"/> again.</summary>
		private async Task<IActionResult> LaborRuleConfirmAsync(LaborRuleGate gate, string action, string cancelUrl, params (string Name, string Value)[] fields)
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var name in await _departmentService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
				if (name != null && !String.IsNullOrWhiteSpace(name.UserId))
					names.TryAdd(name.UserId, name.Name);
			var clock = Resgrid.Model.LaborRules.LaborRuleClock.For(await _departmentService.GetDepartmentByIdAsync(DepartmentId, false));

			return View("LaborRuleConfirm", new LaborRuleConfirmView
			{
				Controller = "Shifts",
				Action = action,
				Fields = fields.Where(f => f.Value != null).Select(f => new KeyValuePair<string, string>(f.Name, f.Value)).ToList(),
				Findings = LaborRuleFormat.Findings(gate, id => names.TryGetValue(id, out var n) ? n : id, clock),
				Outcome = gate.Outcome,
				IsOverride = gate.Items.Any(i => i.Result != null && i.Result.IsBlocked && i.CanOverride),
				CancelUrl = cancelUrl,
				Reason = gate.Reason
			});
		}

		/// <summary>After the action succeeded: records the overrides and adds the findings to the page's message.</summary>
		private async Task LaborRuleCompleteAsync(LaborRuleGate gate, CancellationToken cancellationToken, int? recorded = null)
		{
			if (gate == null || !gate.HasFindings)
				return;
			var overrides = recorded ?? await _laborRulesService.CompleteGateAsync(gate, UserId, cancellationToken);
			var text = LaborRuleFormat.Flash(gate);
			if (overrides > 0)
				text = Resgrid.Localization.Areas.User.LaborRules.LaborRulesText.Get("FlashOverride") + " " + text;
			var current = TempData?[MessageKey] as string;
			SetMessage(String.IsNullOrWhiteSpace(current) ? text : current + " " + text, "warning");
		}

		/// <summary>The same standing roster (person and group), ignoring order and user id case.</summary>
		private static bool SamePersonnel(IEnumerable<ShiftPerson> current, IEnumerable<ShiftPerson> posted)
		{
			static string Key(ShiftPerson x) => (x.UserId ?? "").ToUpperInvariant() + "|" + (x.GroupId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "");

			var before = new HashSet<string>((current ?? Enumerable.Empty<ShiftPerson>()).Where(x => x != null).Select(Key));
			var after = new HashSet<string>((posted ?? Enumerable.Empty<ShiftPerson>()).Where(x => x != null).Select(Key));
			return before.SetEquals(after);
		}

		private static bool SameUser(string a, string b)
		{
			return a != null && b != null && String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
		}

		#endregion Helpers

		#region Dispatchers on duty helpers

		/// <summary>
		/// The new / edit shift "Dispatchers on duty" section: the shift's stored settings (or, re-rendering after a failed
		/// save, what was posted), its break plan and the people who can be on its standing roster.
		/// </summary>
		private async Task<ShiftDispatchSectionView> BuildDispatchSectionAsync(Shift shift, ShiftDispatchSectionView posted, bool showStandingRoster, IFormCollection form)
		{
			var config = await _dispatcherDeskConfigService.GetConfigAsync(DepartmentId) ?? new DispatcherDeskConfig();
			var settings = shift != null && posted == null ? await _shiftDispatchersService.GetSettingsForShiftAsync(shift.ShiftId) : null;
			var section = posted ?? new ShiftDispatchSectionView();

			if (posted == null && settings != null)
			{
				section.IsEnabled = settings.IsEnabled;
				section.IsDispatchOnly = settings.IsDispatchOnly;
				section.RequiredDispatchers = settings.RequiredDispatchers;
				section.MinimumOnDesk = settings.MinimumOnDesk;
				section.AllowSelfScheduledBreaks = settings.AllowSelfScheduledBreaks;
			}

			section.BreakPlan = form != null
				? DispatcherDeskForms.ToRows(DispatcherDeskForms.ReadBreakPlan(form))
				: DispatcherDeskForms.ToRows(settings?.GetBreakPlan());
			section.ShowStandingRoster = showStandingRoster;
			section.DepartmentMinimum = config.EffectiveMinimumAvailable();
			section.DeskEnabled = config.Enabled;

			if (!showStandingRoster)
				return section;

			// Who is on the standing roster now: the posted choices on a re-render, otherwise the stored rows with no day. What
			// was on it when the editor first opened travels with the form (see ShiftDispatcherCandidate.WasOnRoster).
			var current = new List<(string UserId, bool IsSupervisor)>();
			var was = new List<(string UserId, bool IsSupervisor)>();

			if (form != null)
			{
				current = DispatcherDeskForms.ReadStandingRoster(form);
				was = ReadPreviousStandingRoster(form) ?? new List<(string UserId, bool IsSupervisor)>();
			}
			else if (shift != null)
			{
				current = (await _shiftDispatchersService.GetRosterForShiftAsync(shift.ShiftId) ?? new List<ShiftDispatcher>())
					.Where(x => x != null && !x.ShiftDayId.HasValue && x.IsActive())
					.Select(x => (x.UserId, x.IsSupervisor))
					.ToList();
				was = current.ToList();
			}

			var names = await GetNamesAsync();
			var selectable = new HashSet<string>((await _departmentService.GetSelectablePersonnelNamesAsync(DepartmentId) ?? new List<PersonName>())
				.Where(x => x != null).Select(x => x.UserId), StringComparer.OrdinalIgnoreCase);
			var dispatchers = new HashSet<string>((await _dispatchAccessService.GetDispatchUserIdsAsync(DepartmentId) ?? new List<string>())
				.Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.OrdinalIgnoreCase);

			// New picks come from the selectable people with the Dispatch login. Someone already on the roster stays editable while
			// they still have the login, even when they are no longer selectable (hidden from lists): only a lost login takes
			// them off on save, as the badge says.
			var pickable = dispatchers.Where(x => selectable.Contains(x)).ToList();

			foreach (var userId in pickable.Concat(current.Select(x => x.UserId)).Concat(was.Select(x => x.UserId)).Distinct(StringComparer.OrdinalIgnoreCase))
			{
				var onRoster = current.FirstOrDefault(x => SameUser(x.UserId, userId));
				var before = was.FirstOrDefault(x => SameUser(x.UserId, userId));

				section.Candidates.Add(new ShiftDispatcherCandidate
				{
					UserId = userId,
					Name = NameFor(names, userId),
					OnRoster = onRoster.UserId != null,
					IsSupervisor = onRoster.UserId != null && onRoster.IsSupervisor,
					WasOnRoster = before.UserId != null,
					WasSupervisor = before.UserId != null && before.IsSupervisor,
					IsEligible = dispatchers.Contains(userId)
				});
			}

			section.Candidates = section.Candidates.OrderByDescending(x => x.OnRoster).ThenBy(x => x.Name).ToList();

			return section;
		}

		/// <summary>
		/// Saves the posted "Dispatchers on duty" section. Nothing happens unless the page rendered the section, and a shift that
		/// never took dispatchers gets no settings row until they are turned on. Turning dispatchers off keeps the standing
		/// roster for when they are turned back on.
		/// </summary>
		private async Task SaveDispatchSectionAsync(Shift shift, ShiftDispatchSectionView posted, IFormCollection form, CancellationToken cancellationToken)
		{
			if (shift == null || posted == null || form == null || !String.Equals(form["DispatchSectionPosted"], "true", StringComparison.OrdinalIgnoreCase))
				return;

			var existing = await _shiftDispatchersService.GetSettingsForShiftAsync(shift.ShiftId);

			if (existing == null && !posted.IsEnabled)
				return;

			var settings = existing ?? new ShiftDispatchSetting();
			settings.DepartmentId = DepartmentId;
			settings.ShiftId = shift.ShiftId;
			settings.IsEnabled = posted.IsEnabled;
			settings.IsDispatchOnly = posted.IsDispatchOnly;
			settings.RequiredDispatchers = Math.Max(0, Math.Min(posted.RequiredDispatchers, 100));
			settings.MinimumOnDesk = Math.Max(0, Math.Min(posted.MinimumOnDesk, 100));
			settings.AllowSelfScheduledBreaks = posted.AllowSelfScheduledBreaks;
			settings.SetBreakPlan(DispatcherDeskForms.ReadBreakPlan(form));

			var saved = await _shiftDispatchersService.SaveSettingsAsync(DepartmentId, settings, UserId, cancellationToken);

			if (saved == null || !saved.Success)
			{
				SetDeskError(saved);
				return;
			}

			if (shift.AssignmentType != (int)ShiftAssignmentTypes.Assigned || !posted.IsEnabled)
				return;

			// The editor's changes against the roster as it is now (another manager may have added someone since this page opened,
			// and dispatchers it could not show stay); a form without the opening roster (an older page) replaces it as before.
			var previous = ReadPreviousStandingRoster(form);
			var roster = previous != null
				? await _shiftDispatchersService.UpdateStandingRosterAsync(DepartmentId, shift.ShiftId, previous, DispatcherDeskForms.ReadStandingRoster(form), UserId, cancellationToken)
				: await _shiftDispatchersService.SetStandingRosterAsync(DepartmentId, shift.ShiftId, DispatcherDeskForms.ReadStandingRoster(form), UserId, cancellationToken);

			if (roster == null || !roster.Success)
				SetDeskError(roster);
		}

		internal const string RosterEditField = "dispatchRosterEdit";
		internal const string RosterWasField = "dispatchRosterWas";
		internal const string SupervisorWasField = "dispatchSupervisorWas";

		/// <summary>
		/// The standing roster as the editor showed it when it opened (posted back by the section), or null for a form that does
		/// not carry it.
		/// </summary>
		internal static List<(string UserId, bool IsSupervisor)> ReadPreviousStandingRoster(IFormCollection form)
		{
			if (form == null || !String.Equals(form[RosterEditField], "1", StringComparison.Ordinal))
				return null;

			static IEnumerable<string> values(StringValues raw) => raw
				.SelectMany(x => (x ?? String.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
				.Where(x => !String.IsNullOrWhiteSpace(x));

			var supervisors = new HashSet<string>(values(form[SupervisorWasField]), StringComparer.OrdinalIgnoreCase);

			return values(form[RosterWasField]).Concat(supervisors)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.Select(x => (x, supervisors.Contains(x)))
				.ToList();
		}

		/// <summary>The day page's "Dispatchers on duty" block; null when the shift takes no dispatchers.</summary>
		private async Task<ShiftDayDispatchView> BuildDayDispatchAsync(ShiftDaySchedule schedule, ShiftLookups lookups, ShiftDayView day)
		{
			try
			{
				var settings = await _shiftDispatchersService.GetSettingsForShiftAsync(schedule.Shift.ShiftId);

				if (settings == null || !settings.IsEnabled)
					return null;

				var shift = schedule.Shift;
				var canManage = lookups.Scope.CanManageShift(shift);
				var roster = (await _shiftDispatchersService.GetDayRosterAsync(DepartmentId, schedule.Day.ShiftDayId) ?? new List<DispatcherDutyWindow>())
					.Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId))
					.GroupBy(x => x.UserId, StringComparer.OrdinalIgnoreCase)
					.Select(x => x.OrderBy(w => w.IsPending).First())
					.ToList();

				var view = new ShiftDayDispatchView
				{
					ShiftDayId = schedule.Day.ShiftDayId,
					IsDispatchOnly = settings.IsDispatchOnly,
					RequiredDispatchers = settings.RequiredDispatchers,
					IsSignupShift = shift.AssignmentType == (int)ShiftAssignmentTypes.Signup,
					RequireApproval = shift.RequireApproval == true,
					IsOver = day.IsOver,
					CanManage = canManage
				};

				foreach (var window in roster.OrderBy(x => x.IsPending).ThenBy(x => lookups.NameFor(x.UserId)))
				{
					var isYou = SameUser(window.UserId, UserId);

					view.Rows.Add(new ShiftDayDispatcherRow
					{
						UserId = window.UserId,
						Name = lookups.NameFor(window.UserId),
						ShiftDispatcherId = window.ShiftDispatcherId,
						IsSupervisor = window.IsSupervisor,
						IsPending = window.IsPending,
						OnLeave = window.OnLeave,
						Source = window.Source,
						IsYou = isYou,
						Start = window.StartUtc.TimeConverter(lookups.Department),
						End = window.EndUtc.TimeConverter(lookups.Department),
						CanReview = canManage && window.IsPending && !day.IsOver,
						CanRemove = canManage && !window.IsPending && !day.IsOver,
						CanWithdraw = isYou && !canManage && window.Source == (int)ShiftDispatcherSources.Signup && !day.IsOver
					});
				}

				var onDay = new HashSet<string>(roster.Select(x => x.UserId), StringComparer.OrdinalIgnoreCase);

				view.CanSignup = view.IsSignupShift && !day.IsOver && !onDay.Contains(UserId) &&
				                 await _shiftDispatchersService.IsEligibleDispatcherAsync(DepartmentId, UserId);

				if (canManage && !day.IsOver)
				{
					var selectable = new HashSet<string>((await _departmentService.GetSelectablePersonnelNamesAsync(DepartmentId) ?? new List<PersonName>())
						.Where(x => x != null).Select(x => x.UserId), StringComparer.OrdinalIgnoreCase);

					view.AssignOptions = (await _dispatchAccessService.GetDispatchUserIdsAsync(DepartmentId) ?? new List<string>())
						.Where(x => !String.IsNullOrWhiteSpace(x) && selectable.Contains(x) && !onDay.Contains(x))
						.Distinct(StringComparer.OrdinalIgnoreCase)
						.Select(x => new ShiftDayOption { Value = x, Text = lookups.NameFor(x) })
						.OrderBy(x => x.Text)
						.ToList();
				}

				return view;
			}
			catch (Exception ex)
			{
				// The responders' day page must still work when the desk cannot be read.
				Logging.LogException(ex, $"Dispatcher roster for shift day {schedule?.Day?.ShiftDayId} could not be loaded.");
				return null;
			}
		}

		/// <summary>The On Duty page's dispatcher block: who is on the desk, their state, break and work.</summary>
		private async Task<OnDutyDispatchersView> BuildOnDutyDispatchersAsync(ShiftLookups lookups)
		{
			try
			{
				var now = DateTime.UtcNow;
				var snapshot = await _dispatcherPresenceService.GetDeskAsync(DepartmentId, now);

				if (snapshot == null)
					return null;

				var queueCount = snapshot.Queue?.Count(x => x != null && x.State == (int)DispatcherQueueItemStates.Queued) ?? 0;

				// Work waiting with nobody on the desk is exactly what this block must show; only an empty desk with an empty
				// queue has nothing to say.
				if ((snapshot.Members == null || !snapshot.Members.Any(x => x != null)) && queueCount == 0)
					return null;

				var view = new OnDutyDispatchersView
				{
					DeskEnabled = snapshot.Enabled,
					MinimumAvailable = snapshot.MinimumAvailable,
					AvailableCount = snapshot.AvailableCount,
					BelowMinimum = snapshot.BelowMinimum,
					QueueCount = queueCount
				};

				foreach (var member in (snapshot.Members ?? new List<DispatcherDeskMember>()).Where(x => x != null).OrderBy(x => x.DisplayState == DispatcherDisplayStates.Offline).ThenBy(x => x.Name ?? lookups.NameFor(x.UserId)))
				{
					var row = new OnDutyDispatcherView
					{
						UserId = member.UserId,
						Name = !String.IsNullOrWhiteSpace(member.Name) ? member.Name : lookups.NameFor(member.UserId),
						State = member.DisplayState,
						IsOnDuty = member.IsOnDuty,
						IsSupervisor = member.IsSupervisor,
						ShiftName = member.Duty?.ShiftName,
						DeviceKind = member.Presence?.DeviceKind,
						AwayReason = member.DisplayState == DispatcherDisplayStates.Away ? member.Presence?.AwayReason : null,
						OverdueMinutes = member.OverdueMinutes,
						HeldItems = member.ActiveItemCount,
						OfferedItems = member.OfferedItemCount
					};

					if (member.ActiveBreak != null && member.DisplayState == DispatcherDisplayStates.OnBreak)
					{
						var dueBack = member.ActiveBreak.ExpectedReturnOn ?? member.ActiveBreak.StartedOn?.AddMinutes(member.ActiveBreak.DurationMinutes);

						row.BreakType = member.ActiveBreak.BreakType;

						if (dueBack.HasValue)
						{
							row.BreakDueBack = dueBack.Value.TimeConverter(lookups.Department);
							row.BreakMinutesLeft = dueBack.Value > now ? (int)Math.Ceiling((dueBack.Value - now).TotalMinutes) : 0;
						}
					}

					view.Dispatchers.Add(row);
				}

				return view;
			}
			catch (Exception ex)
			{
				// The On Duty page must still show the responders when the desk cannot be read.
				Logging.LogException(ex, "Dispatcher desk could not be loaded for the On Duty page.");
				return null;
			}
		}

		private static string TrimNote(string note)
		{
			if (String.IsNullOrWhiteSpace(note))
				return null;

			var trimmed = note.Trim();
			return trimmed.Length <= 500 ? trimmed : trimmed.Substring(0, 500);
		}

		private void SetDeskError<T>(DispatcherDeskResult<T> result)
		{
			SetDeskError(result?.Error ?? DispatcherDeskErrors.InvalidInput);
		}

		private void SetDeskError(DispatcherDeskErrors error)
		{
			if (error == DispatcherDeskErrors.None)
				error = DispatcherDeskErrors.InvalidInput;

			SetMessage(_deskLocalizer["Error." + error].Value, "danger");
		}

		#endregion Dispatchers on duty helpers
	}
}

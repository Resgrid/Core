using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.Shifts;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Roster settings (Shifts SM1, shifts plan §4.3, D6, D10, SF-21, SF-22): department admins choose whether static (unit) crews
	/// count as on duty for dispatch, how certification gaps on roster entries are shown, and whether day views check for overlapping
	/// assignments. Free (D32). Saving moves every cached on-duty read to a new version and is audited (ShiftRosterPolicyChanged).
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	public sealed class ShiftRosterSettingsController : SecureBaseController
	{
		private const string MessageKey = "ShiftRosterSettingsMessage";

		private readonly IRosterService _rosterService;
		private readonly IEventAggregator _eventAggregator;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Shifts.Shifts> _localizer;

		public ShiftRosterSettingsController(IRosterService rosterService, IEventAggregator eventAggregator,
			IStringLocalizer<Resgrid.Localization.Areas.User.Shifts.Shifts> localizer)
		{
			_rosterService = rosterService;
			_eventAggregator = eventAggregator;
			_localizer = localizer;
		}

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			var model = ViewOf(await _rosterService.GetPolicyAsync(DepartmentId, true));
			model.Message = TempData[MessageKey] as string;
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Index(RosterSettingsView input, CancellationToken cancellationToken)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();
			input ??= new RosterSettingsView();

			// A value that failed to bind (a tampered check box or mode) comes through as its default: never save it.
			var modeDefined = Enum.IsDefined(typeof(RosterQualificationModes), input.QualificationMode);
			if (!ModelState.IsValid || !modeDefined)
			{
				if (!modeDefined)
					ModelState.AddModelError(nameof(input.QualificationMode), _localizer["RosterSettingsQualificationInvalid"]);
				FillModes(input);
				return View(input);
			}

			var before = await _rosterService.GetPolicyAsync(DepartmentId, true);
			var saved = await _rosterService.SavePolicyAsync(DepartmentId, new ShiftRosterPolicy
			{
				StaticCrewsOnDuty = input.StaticCrewsOnDuty,
				QualificationMode = input.QualificationMode,
				HideConflicts = input.HideConflicts
			}, cancellationToken);

			_eventAggregator.SendMessage<AuditEvent>(new AuditEvent
			{
				DepartmentId = DepartmentId,
				UserId = UserId,
				Type = AuditLogTypes.ShiftRosterPolicyChanged,
				Before = JsonConvert.SerializeObject(Snapshot(DepartmentId, before)),
				After = JsonConvert.SerializeObject(Snapshot(DepartmentId, saved)),
				Successful = true
			});

			TempData[MessageKey] = _localizer["RosterSettingsSaved"].Value;
			return RedirectToAction(nameof(Index));
		}

		private static object Snapshot(int departmentId, ShiftRosterPolicy policy) => new
		{
			DepartmentId = departmentId,
			policy.StaticCrewsOnDuty,
			policy.QualificationMode,
			policy.HideConflicts
		};

		private RosterSettingsView ViewOf(ShiftRosterPolicy policy)
		{
			policy = (policy ?? new ShiftRosterPolicy()).Normalized();
			var model = new RosterSettingsView
			{
				StaticCrewsOnDuty = policy.StaticCrewsOnDuty,
				QualificationMode = policy.QualificationMode,
				HideConflicts = policy.HideConflicts
			};
			FillModes(model);
			return model;
		}

		private void FillModes(RosterSettingsView model)
		{
			model.QualificationModes = new List<SelectListItem>
			{
				Mode(RosterQualificationModes.Warn, "RosterQualificationWarn", model.QualificationMode),
				Mode(RosterQualificationModes.Off, "RosterQualificationOff", model.QualificationMode),
				Mode(RosterQualificationModes.Block, "RosterQualificationBlock", model.QualificationMode)
			};
		}

		private SelectListItem Mode(RosterQualificationModes mode, string key, int selected) =>
			new SelectListItem(_localizer[key], ((int)mode).ToString(), (int)mode == selected);
	}
}

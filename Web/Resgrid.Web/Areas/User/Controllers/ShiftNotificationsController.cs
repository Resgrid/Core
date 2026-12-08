using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftNotifications;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.ShiftNotifications;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Notification settings and My shift notifications (Shifts SM1, shifts plan SF-19, §8 "Notification noise"). Index: department
	/// admins only (the same rule as Roster settings) edit the shift notice policy (setting 158): digests, quiet hours, the staffing suppression
	/// exemption, approver roles, the before-shift reminder and its lead time. Saving is audited (ShiftNotificationPolicyChanged) by the
	/// notification service. Mine: every member chooses the categories they get and, when the department allows it, a daily digest. Free (D32).
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	public sealed class ShiftNotificationsController : SecureBaseController
	{
		private const string MessageKey = "ShiftNotificationsMessage";

		/// <summary>The categories on My shift notifications, in page order.</summary>
		private static readonly ShiftNotificationCategories[] MemberCategories =
		{
			ShiftNotificationCategories.ShiftChanges,
			ShiftNotificationCategories.Assignments,
			ShiftNotificationCategories.SignupDecisions,
			ShiftNotificationCategories.Trades,
			ShiftNotificationCategories.Approvals,
			ShiftNotificationCategories.Reminders
		};

		private static readonly int AllCategories = MemberCategories.Aggregate(0, (mask, x) => mask | (int)x);

		private readonly IShiftNotificationService _notices;
		private readonly IPersonnelRolesService _rolesService;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftNotifications.ShiftNotifications> _localizer;

		public ShiftNotificationsController(IShiftNotificationService notices, IPersonnelRolesService rolesService,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftNotifications.ShiftNotifications> localizer)
		{
			_notices = notices;
			_rolesService = rolesService;
			_localizer = localizer;
		}

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			var model = SettingsOf(await _notices.GetPolicyAsync(DepartmentId, true));
			model.Roles = await RolesAsync();
			model.Shell = Shell("Index", TempData[MessageKey] as string);
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Index(ShiftNotificationSettingsView input, CancellationToken cancellationToken)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();
			input ??= new ShiftNotificationSettingsView();

			var digestMinute = ShiftCallbacksController.ParseMinute(input.DigestTime);
			var quietStart = ShiftCallbacksController.ParseMinute(input.QuietStart);
			var quietEnd = ShiftCallbacksController.ParseMinute(input.QuietEnd);
			var current = await _notices.GetPolicyAsync(DepartmentId, true) ?? new ShiftNotificationPolicy();

			// A time is needed only where it is used; a field left out of the post keeps the stored value.
			if (input.DigestAllowed && !digestMinute.HasValue)
				ModelState.AddModelError(nameof(input.DigestTime), _localizer["DigestTimeInvalid"]);
			if (input.QuietHoursEnabled && (!quietStart.HasValue || !quietEnd.HasValue))
				ModelState.AddModelError(nameof(input.QuietStart), _localizer["QuietHoursInvalid"]);
			if (input.StartingLeadMinutes < 0 || input.StartingLeadMinutes > ShiftNotificationPolicy.MaxStartingLeadMinutes)
				ModelState.AddModelError(nameof(input.StartingLeadMinutes), _localizer["LeadMinutesInvalid"]);

			if (!ModelState.IsValid)
			{
				input.Roles = await RolesAsync();
				input.ApproverRoleIds ??= new List<int>();
				input.Shell = Shell("Index", null);
				return View(input);
			}

			await _notices.SavePolicyAsync(DepartmentId, new ShiftNotificationPolicy
			{
				DigestAllowed = input.DigestAllowed,
				DigestMinuteOfDay = digestMinute ?? current.DigestMinuteOfDay,
				QuietHoursEnabled = input.QuietHoursEnabled,
				QuietStartMinute = quietStart ?? current.QuietStartMinute,
				QuietEndMinute = quietEnd ?? current.QuietEndMinute,
				ExemptFromStaffingSuppression = input.ExemptFromStaffingSuppression,
				// The service keeps only this department's roles.
				ApproverRoleIds = (input.ApproverRoleIds ?? new List<int>()).ToList(),
				RemindersEnabled = input.RemindersEnabled,
				StartingLeadMinutes = input.StartingLeadMinutes
			}, UserId, IpAddressHelper.GetRequestIP(Request, true), Request?.Headers["User-Agent"].ToString(), cancellationToken);

			TempData[MessageKey] = _localizer["SettingsSaved"].Value;
			return RedirectToAction(nameof(Index));
		}

		[HttpGet]
		public async Task<IActionResult> Mine()
		{
			var model = MineOf(await _notices.GetChoicesAsync(DepartmentId, UserId));
			model.Shell = Shell("Mine", TempData[MessageKey] as string);
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Mine(MyShiftNotificationsView input, CancellationToken cancellationToken)
		{
			input ??= new MyShiftNotificationsView();

			// Every category the member did not keep is opted out of (an unchecked box posts nothing).
			var kept = (input.Receive ?? new List<int>()).Aggregate(0, (mask, x) => mask | (x & AllCategories));
			await _notices.SaveChoicesAsync(DepartmentId, UserId, AllCategories & ~kept, input.Digest, cancellationToken);

			TempData[MessageKey] = _localizer["MineSaved"].Value;
			return RedirectToAction(nameof(Mine));
		}

		private ShiftNotificationsShellView Shell(string section, string message) => new ShiftNotificationsShellView
		{
			CanManageDepartment = ClaimsAuthorizationHelper.IsUserDepartmentAdmin(),
			Section = section,
			Message = message
		};

		private async Task<List<PersonnelRole>> RolesAsync() =>
			((await _rolesService.GetRolesForDepartmentAsync(DepartmentId)) ?? new List<PersonnelRole>())
			.Where(x => x != null)
			.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
			.ToList();

		private static ShiftNotificationSettingsView SettingsOf(ShiftNotificationPolicy policy)
		{
			policy = (policy ?? new ShiftNotificationPolicy()).Normalized();
			return new ShiftNotificationSettingsView
			{
				DigestAllowed = policy.DigestAllowed,
				DigestTime = ShiftCallbacksController.FormatMinute(policy.DigestMinuteOfDay),
				QuietHoursEnabled = policy.QuietHoursEnabled,
				QuietStart = ShiftCallbacksController.FormatMinute(policy.QuietStartMinute),
				QuietEnd = ShiftCallbacksController.FormatMinute(policy.QuietEndMinute),
				ExemptFromStaffingSuppression = policy.ExemptFromStaffingSuppression,
				ApproverRoleIds = policy.ApproverRoleIds.ToList(),
				RemindersEnabled = policy.RemindersEnabled,
				StartingLeadMinutes = policy.StartingLeadMinutes
			};
		}

		private MyShiftNotificationsView MineOf(ShiftNotificationChoices choices)
		{
			choices ??= new ShiftNotificationChoices();
			var model = new MyShiftNotificationsView
			{
				Digest = choices.Digest,
				DigestAllowed = choices.DigestAllowed,
				DigestTime = ShiftCallbacksController.FormatMinute(Math.Clamp(choices.DigestMinuteOfDay, 0, ShiftNotificationPolicy.MinutesPerDay - 1))
			};

			foreach (var category in MemberCategories)
			{
				var receive = (choices.OptOutCategories & (int)category) == 0;
				string note = null;
				if (category == ShiftNotificationCategories.Assignments)
					note = _localizer["AssignmentsAlwaysSent"].Value;
				else if (category == ShiftNotificationCategories.Reminders && !choices.RemindersEnabled)
					note = _localizer["RemindersOffNote"].Value;

				model.Categories.Add(new ShiftNotificationCategoryRow
				{
					Value = (int)category,
					Key = category.ToString(),
					Label = _localizer["Category" + category].Value,
					Help = _localizer["Category" + category + "Help"].Value,
					Receive = receive,
					Note = note
				});

				if (receive)
					model.Receive.Add((int)category);
			}

			return model;
		}
	}
}

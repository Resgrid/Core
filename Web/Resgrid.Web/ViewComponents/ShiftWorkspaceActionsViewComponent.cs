using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Helpers;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Web.ViewComponents
{
	/// <summary>
	/// The Shifts workspace header actions (shifts plan SM2 §5.2): New shift, New rotation, Request time off, Print roster and Start
	/// callback, each shown only when the caller may use it and its sub-module is on. Rendered by the workspace shell in the heading's
	/// action area as one text-only menu, after the page's own actions (so a page never grows a row of buttons).
	/// </summary>
	public sealed class ShiftWorkspaceActionsViewComponent : ViewComponent
	{
		private readonly IFeatureToggleService _flags;
		private readonly IAuthorizationService _authorization;
		private readonly IShiftRotationService _rotations;
		private readonly ITimeOffService _timeOff;
		private readonly IVacancyService _vacancies;
		private readonly IRosterShareService _sharing;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftWorkspace.ShiftWorkspace> _text;

		public ShiftWorkspaceActionsViewComponent(IFeatureToggleService flags, IAuthorizationService authorization, IShiftRotationService rotations,
			ITimeOffService timeOff, IVacancyService vacancies, IRosterShareService sharing,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftWorkspace.ShiftWorkspace> text)
		{
			_flags = flags;
			_authorization = authorization;
			_rotations = rotations;
			_timeOff = timeOff;
			_vacancies = vacancies;
			_sharing = sharing;
			_text = text;
		}

		public async Task<IViewComponentResult> InvokeAsync()
		{
			ShiftWorkspaceActionAccess access;
			try
			{
				access = await ReadAccessAsync();
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				// The pages still work from their tabs; the menu just stays away.
				Logging.LogException(ex, "The Shifts workspace header actions could not read every right; no actions shown.");
				access = new ShiftWorkspaceActionAccess();
			}

			return View("~/Areas/User/Views/ShiftWorkspace/_HeaderMenu.cshtml", new ShiftWorkspaceHeaderMenu
			{
				Label = _text["Ws.Actions.Menu"].Value,
				Actions = Build(access, key => _text[key].Value)
			});
		}

		private async Task<ShiftWorkspaceActionAccess> ReadAccessAsync()
		{
			var departmentId = ClaimsAuthorizationHelper.GetDepartmentId();
			var userId = ClaimsAuthorizationHelper.GetUserId();
			var access = new ShiftWorkspaceActionAccess
			{
				WorkspaceOn = await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, departmentId, true)
			};

			var scope = await _authorization.GetShiftManagementScopeAsync(userId, departmentId) ?? ShiftManagementScope.None();
			// ShiftWorkspaceController.Editor's rule for a new shift (and the classic NewShift's claim).
			access.CanCreateShift = ClaimsAuthorizationHelper.CanCreateShift() && (scope.IsSupervisor || scope.CanCreateSignupShifts);

			if (await _rotations.IsEnabledAsync(departmentId))
			{
				var rotation = await _rotations.GetAccessAsync(departmentId, userId);
				access.CanManageRotations = rotation != null && rotation.Enabled && (rotation.IsDepartmentAdmin || rotation.CanManage);
			}

			access.TimeOff = await _timeOff.IsEnabledAsync(departmentId);

			if (await _vacancies.IsEnabledAsync(departmentId))
				access.CanStartCallback = (await _vacancies.GetAccessAsync(departmentId, userId))?.CanManageAny == true;

			var share = await _sharing.GetAccessAsync(departmentId, userId);
			access.CanPrintRoster = share != null && share.Enabled && share.IsMember;

			return access;
		}

		/// <summary>The actions <paramref name="access"/> allows, in §5.2 order (pure; unit tested).</summary>
		public static List<ShiftWorkspaceHeaderAction> Build(ShiftWorkspaceActionAccess access, Func<string, string> text)
		{
			access ??= new ShiftWorkspaceActionAccess();
			var actions = new List<ShiftWorkspaceHeaderAction>();

			if (access.CanCreateShift)
				actions.Add(access.WorkspaceOn
					? new ShiftWorkspaceHeaderAction("shiftActionNewShift", text("Ws.Actions.NewShift"), "ShiftWorkspace", "Editor")
					: new ShiftWorkspaceHeaderAction("shiftActionNewShift", text("Ws.Actions.NewShift"), "Shifts", "NewShift"));
			if (access.CanManageRotations)
				actions.Add(new ShiftWorkspaceHeaderAction("shiftActionNewRotation", text("Ws.Actions.NewRotation"), "ShiftRotations", "Pattern"));
			if (access.TimeOff)
				actions.Add(new ShiftWorkspaceHeaderAction("shiftActionRequestTimeOff", text("Ws.Actions.RequestTimeOff"), "ShiftTimeOff", "New"));
			if (access.CanPrintRoster)
				actions.Add(new ShiftWorkspaceHeaderAction("shiftActionPrintRoster", text("Ws.Actions.PrintRoster"), "ShiftSharing", "DayRoster"));
			if (access.CanStartCallback)
				actions.Add(new ShiftWorkspaceHeaderAction("shiftActionStartCallback", text("Ws.Actions.StartCallback"), "ShiftCallbacks", "New"));

			return actions;
		}
	}

	/// <summary>What the caller may start from the Shifts workspace heading.</summary>
	public sealed class ShiftWorkspaceActionAccess
	{
		public bool WorkspaceOn { get; set; }
		public bool CanCreateShift { get; set; }
		public bool CanManageRotations { get; set; }
		public bool TimeOff { get; set; }
		public bool CanPrintRoster { get; set; }
		public bool CanStartCallback { get; set; }
	}

	public sealed class ShiftWorkspaceHeaderAction
	{
		public ShiftWorkspaceHeaderAction(string id, string label, string controller, string action)
		{
			Id = id;
			Label = label;
			Controller = controller;
			Action = action;
		}

		public string Id { get; }
		public string Label { get; }
		public string Controller { get; }
		public string Action { get; }
	}

	public sealed class ShiftWorkspaceHeaderMenu
	{
		public string Label { get; set; }
		public List<ShiftWorkspaceHeaderAction> Actions { get; set; } = new List<ShiftWorkspaceHeaderAction>();
	}
}

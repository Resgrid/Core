using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Filters
{
	/// <summary>A page to send the browser to: controller, action and route values (area User).</summary>
	public sealed class ShiftsPageRoute
	{
		public ShiftsPageRoute(string controller, string action, IDictionary<string, object> values = null)
		{
			Controller = controller;
			Action = action;
			Values = values ?? new Dictionary<string, object>();
		}

		public string Controller { get; }
		public string Action { get; }
		public IDictionary<string, object> Values { get; }
	}

	/// <summary>
	/// Shifts SM2 direct replace (shifts plan §5.2): with the Shifts.Workspace flag on, the classic shift pages open their workspace
	/// replacements; with it off, the workspace pages that replace a classic page open the classic one. Old links, bookmarks and
	/// links in sent emails and notices therefore work whichever way the flag is set, and never loop (the two maps never apply
	/// together: one is used while the flag is on, the other while it is off). Only GET pages move; every POST endpoint stays.
	/// </summary>
	public static class ShiftsWorkspaceRoutes
	{
		public const string ClassicController = "Shifts";
		public const string WorkspaceController = "ShiftWorkspace";
		public const string ScheduleController = "ShiftSchedule";

		/// <summary>The classic GET pages that have a workspace replacement.</summary>
		public static readonly IReadOnlyCollection<string> ClassicActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"ViewShift", "Signup", "ShiftDaySignup", "NewShift", "EditShiftDetails", "EditShiftDays", "EditShiftGroups", "Approvals", "YourShifts"
		};

		/// <summary>The workspace page for a classic GET page (flag on); null when the page stays (or the request lacks its id).</summary>
		public static ShiftsPageRoute ToWorkspace(string action, Func<string, string> query)
		{
			if (String.IsNullOrWhiteSpace(action))
				return null;

			switch (action.ToLowerInvariant())
			{
				case "viewshift":
				case "signup":
				case "shiftdaysignup":
					{
						var shiftDayId = Id(query, "shiftDayId");
						return shiftDayId > 0 ? new ShiftsPageRoute(WorkspaceController, "Day", new Dictionary<string, object> { ["shiftDayId"] = shiftDayId }) : null;
					}
				case "newshift":
					return new ShiftsPageRoute(WorkspaceController, "Editor");
				case "editshiftdetails":
				case "editshiftdays":
				case "editshiftgroups":
					{
						var shiftId = Id(query, "shiftId");
						return shiftId > 0 ? new ShiftsPageRoute(WorkspaceController, "Editor", new Dictionary<string, object> { ["shiftId"] = shiftId }) : null;
					}
				case "approvals":
					return new ShiftsPageRoute(ScheduleController, "Approvals");
				case "yourshifts":
					return new ShiftsPageRoute(ScheduleController, "MySchedule");
				default:
					return null;
			}
		}

		/// <summary>The classic page for a workspace page that replaces one (flag off); null when there is none (the page stays 404).</summary>
		public static ShiftsPageRoute ToClassic(string controller, string action, Func<string, string> query)
		{
			if (String.IsNullOrWhiteSpace(controller) || String.IsNullOrWhiteSpace(action))
				return null;

			var key = controller.ToLowerInvariant() + "/" + action.ToLowerInvariant();
			switch (key)
			{
				case "shiftworkspace/day":
					{
						var shiftDayId = Id(query, "shiftDayId");
						return shiftDayId > 0 ? new ShiftsPageRoute(ClassicController, "ViewShift", new Dictionary<string, object> { ["shiftDayId"] = shiftDayId }) : null;
					}
				case "shiftworkspace/editor":
					{
						var shiftId = Id(query, "shiftId");
						return shiftId > 0
							? new ShiftsPageRoute(ClassicController, "EditShiftDetails", new Dictionary<string, object> { ["shiftId"] = shiftId })
							: new ShiftsPageRoute(ClassicController, "NewShift");
					}
				case "shiftschedule/myschedule":
					return new ShiftsPageRoute(ClassicController, "YourShifts");
				case "shiftschedule/approvals":
					return new ShiftsPageRoute(ClassicController, "Approvals");
				default:
					return null;
			}
		}

		/// <summary>The redirect for a route (area User).</summary>
		public static RedirectToActionResult Redirect(ShiftsPageRoute route)
		{
			var values = new Dictionary<string, object>(route.Values) { ["area"] = "User" };
			return new RedirectToActionResult(route.Action, route.Controller, values);
		}

		/// <summary>A query value from the request (case-insensitive), for <see cref="ToWorkspace"/> and <see cref="ToClassic"/>.</summary>
		public static Func<string, string> QueryOf(HttpRequest request)
		{
			return name => request?.Query != null && request.Query.TryGetValue(name, out var value) ? value.ToString() : null;
		}

		private static int Id(Func<string, string> query, string name)
		{
			var raw = query?.Invoke(name);
			return Int32.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : 0;
		}
	}

	/// <summary>
	/// On ShiftsController: a classic GET page with a workspace replacement redirects to it while the Shifts.Workspace flag is on
	/// (<see cref="ShiftsWorkspaceRoutes.ToWorkspace"/>). The flag fails closed, so a failed read keeps the classic page.
	/// </summary>
	public sealed class ShiftsWorkspaceRedirectFilter : IAsyncActionFilter
	{
		private readonly IFeatureToggleService _flags;
		private readonly IDepartmentSettingsService _departmentSettings;

		public ShiftsWorkspaceRedirectFilter(IFeatureToggleService flags, IDepartmentSettingsService departmentSettings)
		{
			_flags = flags;
			_departmentSettings = departmentSettings;
		}

		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			var request = context.HttpContext?.Request;
			var action = context.RouteData?.Values["action"]?.ToString();

			if (request == null || !HttpMethods.IsGet(request.Method) || action == null || !ShiftsWorkspaceRoutes.ClassicActions.Contains(action))
			{
				await next();
				return;
			}

			var route = ShiftsWorkspaceRoutes.ToWorkspace(action, ShiftsWorkspaceRoutes.QueryOf(request));
			if (route != null && await IsWorkspaceOnAsync(ClaimsAuthorizationHelper.GetDepartmentId()))
			{
				context.Result = ShiftsWorkspaceRoutes.Redirect(route);
				return;
			}

			await next();
		}

		private async Task<bool> IsWorkspaceOnAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;

			try
			{
				// The workspace pages are 404 while the Shifts module is off: keep the classic page then.
				var modules = await _departmentSettings.GetDepartmentModuleSettingsAsync(departmentId);
				if (modules != null && modules.ShiftsDisabled)
					return false;

				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, departmentId, true);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts workspace: the flag could not be read; the classic page stays.");
				return false;
			}
		}
	}
}

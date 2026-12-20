using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Framework;
using Resgrid.Model.Services;

namespace Resgrid.Web.Filters
{
	/// <summary>
	/// Global filter for departments made through sign up that are not active yet (<see cref="IDepartmentActivationService"/>): until
	/// the member who registered the department verifies their email address, the User area shows them only their profile (where the
	/// verify controls are, and where a mistyped address can be corrected), the plan pages, account security and account deletion.
	/// Any other page redirects to the profile, and any other request is refused with 403. Runs before
	/// <see cref="RequireActivePlanFilter"/>, which may then send them to choose a plan (the plan pages are open to them).
	/// Fails open when the check itself fails, like the plan filter: an outage must not lock out every department.
	/// </summary>
	public class RequireDepartmentActivationFilter(IDepartmentActivationService activation) : IAsyncActionFilter
	{
		/// <summary>Set on the request when the department is pending, for the profile page's banner.</summary>
		public const string PendingItemKey = "Resgrid.DepartmentPendingActivation";

		private static readonly HashSet<string> OpenControllers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"Account", "AccountSecurity", "Subscription"
		};

		private static readonly HashSet<string> OpenActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"Home/EditUserProfile", "Home/SendContactVerificationCode", "Home/ConfirmContactVerificationCode", "Home/ValidatePhoneNumber",
			"Home/GetEmergencyContacts", "Home/SaveEmergencyContact", "Home/DeleteEmergencyContact",
			"Personnel/GetRoles", "Personnel/GetRolesForUser"
		};

		/// <summary>Whether a pending department may use this User-area action.</summary>
		public static bool IsOpenWhilePending(string controller, string action) =>
			OpenControllers.Contains(controller ?? string.Empty) || OpenActions.Contains($"{controller}/{action}");

		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			var user = context.HttpContext.User;
			var area = context.RouteData.Values["area"]?.ToString();
			var departmentClaim = user?.FindFirst(ClaimTypes.PrimaryGroupSid)?.Value;

			if (user?.Identity == null || !user.Identity.IsAuthenticated || !string.Equals(area, "User", StringComparison.OrdinalIgnoreCase) ||
			    !int.TryParse(departmentClaim, out var departmentId) || departmentId <= 0)
			{
				await next();
				return;
			}

			bool pending;
			try
			{
				pending = await activation.IsPendingAsync(departmentId, context.HttpContext.RequestAborted);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"RequireDepartmentActivationFilter could not check department {departmentId}; failing open.");
				pending = false;
			}

			if (!pending)
			{
				await next();
				return;
			}

			var controller = context.RouteData.Values["controller"]?.ToString();
			var action = context.RouteData.Values["action"]?.ToString();
			if (IsOpenWhilePending(controller, action))
			{
				context.HttpContext.Items[PendingItemKey] = true;
				await next();
				return;
			}

			if (HttpMethods.IsGet(context.HttpContext.Request.Method) && !IsAjax(context.HttpContext.Request))
			{
				context.Result = new RedirectToActionResult("EditUserProfile", "Home",
					new { area = "User", userId = user.FindFirst(ClaimTypes.PrimarySid)?.Value });
				return;
			}

			context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
		}

		private static bool IsAjax(HttpRequest request) =>
			string.Equals(request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase) ||
			request.Headers["Accept"].ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);
	}
}

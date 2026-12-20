using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.ViewComponents
{
	/// <summary>
	/// The bar at the top of every signed-in page that tells members their email address or mobile number is not verified, and so
	/// gets no messages, dispatches or notifications, with a link to verify it on their profile. Email goes only to verified
	/// addresses (<see cref="ContactVerificationExtensions.IsContactMethodAllowedForSending"/>) and texts only to numbers that may be
	/// sent to (<see cref="ContactVerificationExtensions.IsPhoneNumberAllowedForSending"/>, which still allows numbers from before
	/// verification for now), so the bar shows only for what is actually blocked, and is how members find out. Not shown on the
	/// profile editor itself, which has its own verify controls.
	/// </summary>
	public sealed class ContactVerificationPromptViewComponent(IUserProfileService userProfileService) : ViewComponent
	{
		public async Task<IViewComponentResult> InvokeAsync()
		{
			try
			{
				var controller = ViewContext.RouteData.Values["controller"]?.ToString();
				var action = ViewContext.RouteData.Values["action"]?.ToString();
				if (string.Equals(controller, "Home", StringComparison.OrdinalIgnoreCase) && string.Equals(action, "EditUserProfile", StringComparison.OrdinalIgnoreCase))
					return Content(string.Empty);

				var userId = ClaimsAuthorizationHelper.GetUserId();
				if (string.IsNullOrWhiteSpace(userId))
					return Content(string.Empty);

				var profile = await userProfileService.GetProfileByUserIdAsync(userId);
				if (profile == null || !NeedsVerification(profile))
					return Content(string.Empty);

				return View("~/Areas/User/Views/Shared/_ContactVerificationPrompt.cshtml", userId);
			}
			catch (OperationCanceledException) { throw; }
			catch (Exception) { return Content(string.Empty); } // A reminder bar never blocks the page.
		}

		/// <summary>True when the member's email, or a mobile number they entered, cannot be sent to until they verify it.</summary>
		public static bool NeedsVerification(UserProfile profile)
		{
			if (profile == null)
				return false;

			if (!profile.EmailVerified.IsContactMethodAllowedForSending())
				return true;

			return !string.IsNullOrWhiteSpace(profile.MobileNumber) && !profile.MobileNumberVerified.IsPhoneNumberAllowedForSending();
		}
	}
}

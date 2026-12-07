using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Framework;
using Resgrid.Model.Services;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.ViewComponents
{
	/// <summary>
	/// The "Time off" button in the Shifts pages' heading buttons (Shifts SM4). Renders nothing while the Shifts.TimeOff flag is off, or when
	/// the flag cannot be read; the Shifts page stands alone.
	/// </summary>
	public sealed class ShiftTimeOffButtonViewComponent(ITimeOffService timeOff) : ViewComponent
	{
		public async Task<IViewComponentResult> InvokeAsync()
		{
			try
			{
				if (!await timeOff.IsEnabledAsync(ClaimsAuthorizationHelper.GetDepartmentId()))
					return Content(string.Empty);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "The Shifts time off button could not be shown.");
				return Content(string.Empty);
			}

			return View("~/Areas/User/Views/ShiftTimeOff/_ShiftsButton.cshtml");
		}
	}
}

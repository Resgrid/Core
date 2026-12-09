using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Web.Areas.User.Models.ScheduleAssistant;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.ViewComponents
{
	/// <summary>
	/// Shifts SM9 AI (Enhanced AI, VS29): the "Ask the assistant" panel. On the vacancy detail page (kind "callback") it shows for an open,
	/// not yet started vacancy to a member who may manage it (Manage Vacancies, 150); on the coverage look-ahead (kind "schedule") to a member
	/// the look-ahead shows anything to. Renders nothing unless the Ai.ScheduleAssistant flag, Ai.Enhanced and the Enhanced AI add-on are on,
	/// or when any of that cannot be read; the page stands alone.
	/// </summary>
	public sealed class ScheduleAssistantPanelViewComponent(IScheduleAssistantService assistant, IVacancyService vacancies, IShiftCoverageService coverage,
		IStringLocalizer<Resgrid.Localization.Areas.User.ShiftCallbacks.ShiftCallbacks> callbacksText) : ViewComponent
	{
		public async Task<IViewComponentResult> InvokeAsync(string kind, int id = 0, bool ready = true, int days = 0, int? groupId = null)
		{
			var model = new ScheduleAssistantPanelModel
			{
				Kind = string.Equals(kind, ScheduleAssistantPanelModel.CallbackKind, StringComparison.OrdinalIgnoreCase) ? ScheduleAssistantPanelModel.CallbackKind
					: string.Equals(kind, ScheduleAssistantPanelModel.ScheduleKind, StringComparison.OrdinalIgnoreCase) ? ScheduleAssistantPanelModel.ScheduleKind
					: null,
				Id = id,
				// The assistant's own span is capped (ScheduleAssistantRules.MaxDays); the panel says so when the page looks further ahead.
				Days = ScheduleAssistantRules.ClampDays(days > 0 ? days : (int?)null),
				PageDays = days > 0 ? days : 0,
				GroupId = groupId
			};
			if (model.Kind == null || (model.IsCallback && (!ready || id <= 0)))
				return Content(string.Empty);

			try
			{
				var departmentId = ClaimsAuthorizationHelper.GetDepartmentId();
				var userId = ClaimsAuthorizationHelper.GetUserId();
				if (!await assistant.IsEnabledAsync(departmentId))
					return Content(string.Empty);

				if (model.IsCallback)
				{
					var access = await vacancies.IsEnabledAsync(departmentId) ? await vacancies.GetAccessAsync(departmentId, userId) : null;
					if (access == null || !access.CanManageAny)
						return Content(string.Empty);
					model.FillReasons = Enum.GetValues(typeof(VacancyReasonCodes)).Cast<VacancyReasonCodes>().Where(r => r != VacancyReasonCodes.None)
						.Select(r => new System.Collections.Generic.KeyValuePair<string, string>(((int)r).ToString(CultureInfo.InvariantCulture), callbacksText["Reason." + r].Value))
						.ToList();
				}
				else
				{
					var access = await coverage.GetAccessAsync(departmentId, userId);
					if (access == null || !access.Enabled || !access.CanView)
						return Content(string.Empty);
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "The Shifts schedule assistant panel could not be shown.");
				return Content(string.Empty);
			}

			return View("~/Areas/User/Views/ScheduleAssistant/_Panel.cshtml", model);
		}
	}
}

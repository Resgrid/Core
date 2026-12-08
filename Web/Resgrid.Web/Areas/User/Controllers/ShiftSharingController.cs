using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftSharing;
using Resgrid.Providers.Claims;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Models.ShiftSharing;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Sharing (shifts plan SM1 VS49, SM2 VS5/VS6/VS7): every member's own shift calendar feed ("Subscribe to my shifts"), and for
	/// Share Shift Rosters (permission 152) holders the department calendar feeds, live roster links and station displays (a group-locked
	/// holder only over their own groups). Also the printable day roster (print CSS and PDF) and a linked department's roster over a
	/// Department Link that shares Roster. A token's URL is shown once, as the answer to the POST that made it (never stored or redirected
	/// through). <see cref="IRosterShareService"/> enforces every rule; this controller shapes pages. 404 while the Shifts module is off.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ShiftSharingController : SecureBaseController
	{
		public const string ShellKey = "ShiftSharingShell";
		public const string MessageKey = "ShiftSharingMessage";
		public const string ErrorKey = "ShiftSharingError";
		public const int ViewCountDays = 30;
		public const int LinkedRosterDaysAhead = 7;

		private readonly IRosterShareService _shares;
		private readonly IShiftRosterPublishingService _publishing;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IShiftsService _shifts;
		private readonly IUserProfileService _profiles;
		private readonly IDepartmentLinksService _links;
		private readonly IDepartmentSettingsService _settings;
		private readonly IPdfProvider _pdfProvider;
		private readonly ICompositeViewEngine _viewEngine;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftSharing.ShiftSharing> _text;

		private RosterShareAccess _access;

		public ShiftSharingController(IRosterShareService shares, IShiftRosterPublishingService publishing, IDepartmentsService departments,
			IDepartmentGroupsService groups, IShiftsService shifts, IUserProfileService profiles, IDepartmentLinksService links,
			IDepartmentSettingsService settings, IPdfProvider pdfProvider, ICompositeViewEngine viewEngine,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftSharing.ShiftSharing> text)
		{
			_shares = shares;
			_publishing = publishing;
			_departments = departments;
			_groups = groups;
			_shifts = shifts;
			_profiles = profiles;
			_links = links;
			_settings = settings;
			_pdfProvider = pdfProvider;
			_viewEngine = viewEngine;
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

			_access = await _shares.GetAccessAsync(DepartmentId, UserId);
			if (_access == null || !_access.Enabled || !_access.IsMember)
			{
				context.Result = NotFound();
				return;
			}

			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShellKey] = new SharingShellView
			{
				CanShare = _access.CanShareAny,
				Message = isGet ? TempData?[MessageKey] as string : null,
				Error = isGet ? TempData?[ErrorKey] as string : null
			};

			await next();
		}

		private string L(string key) => _text[key].Value;

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null)
				return;
			if (!string.IsNullOrWhiteSpace(message))
				TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error))
				TempData[ErrorKey] = error;
		}

		private string ErrorText(RosterShareErrors error) => error switch
		{
			RosterShareErrors.Disabled => L("ErrorDisabled"),
			RosterShareErrors.NotAllowed => L("ErrorNotAllowed"),
			RosterShareErrors.GroupNotAllowed => L("ErrorGroupNotAllowed"),
			RosterShareErrors.InvalidName => L("ErrorInvalidName"),
			RosterShareErrors.InvalidScope => L("ErrorInvalidScope"),
			RosterShareErrors.InvalidExpiry => L("ErrorInvalidExpiry"),
			RosterShareErrors.InvalidStation => L("ErrorInvalidStation"),
			RosterShareErrors.NotFound => L("ErrorNotFound"),
			_ => L("ErrorNotAllowed")
		};

		// ---------------------------------------------------------------- pages

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			var model = new ShiftSharingIndexView
			{
				Access = _access,
				Department = await _departments.GetDepartmentByIdAsync(DepartmentId),
				MyFeed = await _shares.GetMemberCalendarAsync(DepartmentId, UserId),
				FeedsEnabled = CalendarConfig.ICalFeedEnabled,
				NowUtc = DateTime.UtcNow
			};

			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).Where(g => g != null).ToList();
			model.GroupNames = groups.GroupBy(g => g.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First().Name);

			if (_access.CanShareAny)
			{
				model.DepartmentFeeds = (await _shares.GetTokensAsync(DepartmentId, RosterShareKinds.DepartmentCalendar)).Where(_access.CanManage).ToList();
				if (_access.WorkspaceEnabled)
				{
					model.Links = (await _shares.GetTokensAsync(DepartmentId, RosterShareKinds.RosterLink)).Where(_access.CanManage).ToList();
					model.Displays = (await _shares.GetTokensAsync(DepartmentId, RosterShareKinds.StationDisplay)).Where(_access.CanManage).ToList();
				}

				model.Views = await _shares.GetViewCountsAsync(DepartmentId, ViewCountDays);
				model.Groups = groups.Where(g => _access.CanShareDepartment || _access.GroupIds.Contains(g.DepartmentGroupId))
					.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
				model.Shifts = (await _shifts.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>()).Where(s => s != null)
					.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
				model.ShiftNames = model.Shifts.GroupBy(s => s.ShiftId).ToDictionary(g => g.Key, g => g.First().Name);

				var profiles = await _profiles.GetAllProfilesForDepartmentAsync(DepartmentId) ?? new Dictionary<string, UserProfile>();
				foreach (var creator in model.DepartmentFeeds.Concat(model.Links).Concat(model.Displays).Select(t => t.CreatedByUserId)
					         .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase))
				{
					var profile = profiles.FirstOrDefault(p => string.Equals(p.Key, creator, StringComparison.OrdinalIgnoreCase)).Value;
					if (profile != null)
						model.CreatorNames[creator] = profile.FullName.AsFirstNameLastName;
				}
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> CreateMyFeed(CancellationToken cancellationToken)
		{
			var outcome = await _shares.IssueAsync(new RosterShareRequest { DepartmentId = DepartmentId, Kind = RosterShareKinds.MemberCalendar }, UserId, cancellationToken);
			if (!outcome.Success)
			{
				Flash(error: ErrorText(outcome.Error));
				return RedirectToAction("Index");
			}

			return Issued(outcome, RosterShareKinds.MemberCalendar);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> RevokeMyFeed(CancellationToken cancellationToken)
		{
			var mine = await _shares.GetMemberCalendarAsync(DepartmentId, UserId);
			if (mine != null)
				await _shares.RevokeAsync(DepartmentId, mine.RosterShareTokenId, UserId, cancellationToken);

			Flash(L("MyFeedRevoked"));
			return RedirectToAction("Index");
		}

		/// <summary>A department feed, live roster link or station display (permission 152; links and displays need the workspace flag).</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Create(int kind, string name, List<int> groupIds, List<int> shiftIds, int? daysAhead, bool includeNames,
			bool includeStatic, bool showMap, int? stationGroupId, int? expiresInDays, CancellationToken cancellationToken)
		{
			if (kind != (int)RosterShareKinds.DepartmentCalendar && kind != (int)RosterShareKinds.RosterLink && kind != (int)RosterShareKinds.StationDisplay)
				return BadRequest();

			var request = new RosterShareRequest
			{
				DepartmentId = DepartmentId,
				Kind = (RosterShareKinds)kind,
				Name = name,
				ExpiresInDays = kind == (int)RosterShareKinds.RosterLink ? expiresInDays : null,
				Scope = new RosterShareScope
				{
					GroupIds = groupIds ?? new List<int>(),
					ShiftIds = shiftIds ?? new List<int>(),
					IncludeNames = includeNames,
					IncludeStatic = includeStatic,
					DaysAhead = daysAhead ?? new RosterShareScope().DaysAhead,
					ShowMap = showMap,
					StationGroupId = stationGroupId
				}
			};

			var outcome = await _shares.IssueAsync(request, UserId, cancellationToken);
			if (!outcome.Success)
			{
				Flash(error: ErrorText(outcome.Error));
				return RedirectToAction("Index");
			}

			return Issued(outcome, request.Kind);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Rotate(int id, CancellationToken cancellationToken)
		{
			var outcome = await _shares.RotateAsync(DepartmentId, id, UserId, cancellationToken);
			if (!outcome.Success)
			{
				Flash(error: ErrorText(outcome.Error));
				return RedirectToAction("Index");
			}

			return Issued(outcome, (RosterShareKinds)outcome.Token.Kind);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Revoke(int id, CancellationToken cancellationToken)
		{
			var outcome = await _shares.RevokeAsync(DepartmentId, id, UserId, cancellationToken);
			if (outcome.Success)
				Flash(L("Revoked"));
			else
				Flash(error: ErrorText(outcome.Error));
			return RedirectToAction("Index");
		}

		/// <summary>The answer to the POST that made a token: the only time its URL is shown. no-store, never cached or stored in TempData.</summary>
		private IActionResult Issued(RosterShareOutcome outcome, RosterShareKinds kind)
		{
			Response.Headers["Cache-Control"] = "no-store";
			Response.Headers["Referrer-Policy"] = "no-referrer";
			var url = RosterShareUrls.FullUrl(kind, outcome.PlainToken);
			var calendar = kind == RosterShareKinds.MemberCalendar || kind == RosterShareKinds.DepartmentCalendar;
			return View("Issued", new ShiftSharingIssuedView
			{
				Kind = kind,
				Name = outcome.Token?.Name,
				Url = url,
				WebcalUrl = calendar ? RosterShareUrls.Webcal(url) : null,
				ExpiresOnUtc = outcome.Token?.ExpiresOnUtc
			});
		}

		// ---------------------------------------------------------------- day roster (VS5)

		[HttpGet]
		public async Task<IActionResult> DayRoster(string date, int? groupId, CancellationToken cancellationToken)
		{
			var model = await DayRosterModelAsync(date, groupId, cancellationToken);
			return model == null ? NotFound() : View(model);
		}

		[HttpGet]
		public async Task<IActionResult> DayRosterPdf(string date, int? groupId, CancellationToken cancellationToken)
		{
			var model = await DayRosterModelAsync(date, groupId, cancellationToken);
			if (model == null)
				return NotFound();

			model.ForPdf = true;
			var html = await RenderViewToStringAsync("DayRosterPrint", model);
			var pageSize = string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "en", StringComparison.OrdinalIgnoreCase) ? "Letter" : "A4";
			var pdf = _pdfProvider.ConvertHtmlToPdf(html, pageSize);
			return File(pdf, "application/pdf", $"day-roster-{model.Date:yyyy-MM-dd}.pdf");
		}

		private async Task<DayRosterView> DayRosterModelAsync(string date, int? groupId, CancellationToken cancellationToken)
		{
			var department = await _departments.GetDepartmentByIdAsync(DepartmentId);
			if (department == null)
				return null;

			var nowUtc = DateTime.UtcNow;
			var day = ShiftRosterPublishingService.LocalToday(department, nowUtc);
			if (!string.IsNullOrWhiteSpace(date) && DateTime.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
				day = DateTime.SpecifyKind(parsed.Date, DateTimeKind.Unspecified);

			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).Where(g => g != null)
				.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			if (groupId.HasValue && groups.All(g => g.DepartmentGroupId != groupId.Value))
				groupId = null;

			var model = new DayRosterView { Department = department, Date = day, GroupId = groupId, Groups = groups };
			model.GroupName = groupId.HasValue ? groups.First(g => g.DepartmentGroupId == groupId.Value).Name : null;
			try
			{
				model.Roster = await _publishing.GetDayRosterAsync(department, day, groupId, nowUtc, cancellationToken);
			}
			catch (RosterUnavailableException ex)
			{
				Logging.LogException(ex, "Day roster could not read the roster.");
				ViewData[ShellKey] = new SharingShellView { CanShare = _access?.CanShareAny ?? false, Error = L("RosterUnavailable") };
			}

			return model;
		}

		private async Task<string> RenderViewToStringAsync(string viewName, object model)
		{
			var viewResult = _viewEngine.FindView(ControllerContext, viewName, isMainPage: true);
			if (!viewResult.Success)
				throw new InvalidOperationException($"ShiftSharing view '{viewName}' was not found.");

			var viewData = new ViewDataDictionary(ViewData) { Model = model };
			using var writer = new StringWriter();
			var viewContext = new ViewContext(ControllerContext, viewResult.View, viewData, TempData, writer, new HtmlHelperOptions());
			await viewResult.View.RenderAsync(viewContext);
			return writer.ToString();
		}

		// ---------------------------------------------------------------- linked department roster (Department Links, share kind Roster)

		/// <summary>
		/// The other department's roster for the next days, only over an enabled link whose other side shares Roster toward this department
		/// (re-checked on every request, so disabling the link or withdrawing the kind cuts access at once). Names, groups and open positions
		/// only; never contact data. 404 for anything else (the link's existence is not confirmed).
		/// </summary>
		[HttpGet]
		public async Task<IActionResult> LinkedRoster(int linkId, CancellationToken cancellationToken)
		{
			var link = await _links.GetLinkByIdAsync(linkId);
			var sharedId = DepartmentLinkSharing.GetSharedDepartmentId(link, DepartmentId, DepartmentLinkShareTypes.Roster);
			if (!sharedId.HasValue)
				return NotFound();

			var department = await _departments.GetDepartmentByIdAsync(sharedId.Value);
			if (department == null)
				return NotFound();

			var modules = await _settings.GetDepartmentModuleSettingsAsync(department.DepartmentId);
			if (modules != null && modules.ShiftsDisabled)
				return NotFound();

			var model = new LinkedRosterView { LinkId = linkId, DepartmentName = department.Name };
			try
			{
				model.Roster = await _publishing.GetSharedRosterAsync(department,
					new RosterShareScope { IncludeNames = true, IncludeStatic = true, DaysAhead = LinkedRosterDaysAhead }, DateTime.UtcNow, cancellationToken);
			}
			catch (RosterUnavailableException ex)
			{
				Logging.LogException(ex, "Linked roster could not read the roster.");
				ViewData[ShellKey] = new SharingShellView { CanShare = _access?.CanShareAny ?? false, Error = L("RosterUnavailable") };
			}

			return View(model);
		}
	}
}

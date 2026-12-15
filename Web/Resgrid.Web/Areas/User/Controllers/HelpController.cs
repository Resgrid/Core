using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Model.Academy;
using Resgrid.Model.Services;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Services.ReleaseNotes;
using Resgrid.Web.Areas.User.Models.Help;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Help content. A3 in-product guidance (plan §15): the Help center search (free keyword search over the Academy lessons the department
	/// can see and the Admin Assist reference; "How do I…?" through knowledge answers when the department has them), the guided tours per
	/// role and the release's "What's new" lesson, both remembered per member. The legacy count-based Setup Report now lives in Admin
	/// Assist's evidence-based report.
	/// </summary>
	[Area("User")]
	[Authorize]
	public class HelpController : SecureBaseController
	{
		private readonly IAcademyGuidanceService _guidance;
		private readonly IReleaseNotesService _releases;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Academy.AcademyGuidance> _localizer;

		public HelpController(IAcademyGuidanceService guidance, IStringLocalizer<Resgrid.Localization.Areas.User.Academy.AcademyGuidance> localizer, IReleaseNotesService releases)
		{
			_guidance = guidance;
			_releases = releases;
			_localizer = localizer;
		}

		private AcademyGuidanceActor Actor() => new AcademyGuidanceActor
		{
			DepartmentId = DepartmentId,
			UserId = UserId,
			Locale = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
			IsDepartmentAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin(),
			MayAssignTraining = ClaimsAuthorizationHelper.CanAssignTraining()
		};

		private IActionResult Back(string returnUrl, string fallbackAction)
		{
			if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
				return LocalRedirect(returnUrl);
			return RedirectToAction(fallbackAction, "Help", new { area = "User" });
		}

		[HttpGet]
		public IActionResult DashboardTutorial()
		{
			return PartialView();
		}

		[HttpGet]
		public IActionResult SetupReport() => RedirectToAction("SetupReport", "AdminAssist", new { Area = "User" });

		/// <summary>The Help center: keyword search over the Academy and the reference (free), and "How do I…?" (knowledge answers, hidden without them).</summary>
		[HttpGet]
		public async Task<IActionResult> Search(string q, CancellationToken cancellationToken)
		{
			var model = new HelpSearchModel
			{
				Query = (q ?? string.Empty).Trim(),
				AcademyHome = AcademyCatalog.HomeUrl(Config.SystemBehaviorConfig.AcademyUrl)
			};
			if (model.Searched)
				model.Result = await _guidance.SearchAsync(Actor(), model.Query, cancellationToken);
			return View(model);
		}

		[HttpGet]
		public async Task<IActionResult> Tours(CancellationToken cancellationToken)
		{
			return View(new HelpToursModel
			{
				Tours = await _guidance.GetToursAsync(Actor(), cancellationToken),
				Message = TempData["HelpMessage"] as string
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> TourTask(string tour, string task, bool done, string returnUrl, CancellationToken cancellationToken)
		{
			var saved = await _guidance.SetTaskDoneAsync(Actor(), tour, task, done, cancellationToken);
			if (Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase))
				return saved ? Json(new { saved }) : NotFound();
			return saved ? Back(returnUrl, "Tours") : NotFound();
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> ReopenTour(string tour, string returnUrl, CancellationToken cancellationToken)
		{
			if (!await _guidance.ReopenTourAsync(Actor(), tour, cancellationToken))
				return NotFound();
			TempData["HelpMessage"] = _localizer["TourReopened"].Value;
			return Back(returnUrl, "Tours");
		}

		/// <summary>Closes a tour or a release lesson for this member ("tour:…" / "whatsnew:…"); it stays closed.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Dismiss(string key, string returnUrl, CancellationToken cancellationToken)
		{
			var saved = await _guidance.DismissAsync(Actor(), key, cancellationToken);
			if (Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase))
				return saved ? Json(new { saved }) : NotFound();
			return saved ? Back(returnUrl, "Tours") : NotFound();
		}

		[HttpGet]
		public async Task<IActionResult> WhatsNew(string release, CancellationToken cancellationToken, string product = "core", string variant = null, string platform = null, string category = null, string month = null, bool actionsOnly = false)
		{
			if (ReleaseNotesService.Enabled)
			{
				if (!TryReleaseProduct(product, out var line))
					return BadRequest();
				if (release == "2026.12" && line == ReleaseProduct.Core)
					return RedirectToAction(nameof(WhatsNew), new { release = "2026.12.1" });
				var actor = Actor();
				var query = new ReleaseNoteQuery(line, variant, platform);
				var history = await _releases.GetHistoryAsync(actor, query, false, cancellationToken);
				var todayUtc = DateOnly.FromDateTime(DateTime.UtcNow);
				var currentInstalledVersion = line == ReleaseProduct.Core
					? history.Releases.Where(r => r.Installed && !r.Preview)
						.Select(r => ReleaseVersion.TryParse(r.Version, out var rv) ? rv.Key : 0)
						.DefaultIfEmpty(0).Max()
					: 0;
				var actionItems = actor.IsDepartmentAdmin
					? history.Releases.SelectMany(r => r.Items
						.Where(i => i.Category == ReleaseCategory.ActionRequired)
						.Select(i => new ReleaseActionEntry(
							r.Version,
							r.Title,
							r.Variant,
							i,
							currentInstalledVersion > 0 && !string.IsNullOrWhiteSpace(i.ResolvedIn) &&
								ReleaseVersion.TryParse(i.ResolvedIn, out var resolvedKey) && currentInstalledVersion >= resolvedKey.Key,
							i.DueDate.HasValue && i.DueDate.Value < todayUtc)))
						.ToArray()
					: [];
				var visibleReleases = actionsOnly
					? history.Releases.Where(r => r.Items.Any(i => i.Category == ReleaseCategory.ActionRequired)).ToArray()
					: history.Releases;
				var filteredHistory = new ReleaseHistory(history.Generation, visibleReleases);
				var selected = string.IsNullOrEmpty(release)
					? filteredHistory.Releases.FirstOrDefault(r => r.Installed) ?? filteredHistory.Releases.FirstOrDefault()
					: history.Releases.FirstOrDefault(r => r.Version == release && r.Variant == (variant ?? ""));
				if (selected == null && !string.IsNullOrEmpty(release))
				{
					var preview = await _releases.GetHistoryAsync(actor, query, true, cancellationToken);
					selected = preview.Releases.FirstOrDefault(r => r.Version == release && r.Variant == (variant ?? ""));
					if (selected == null)
						return NotFound();
				}
				var coreUpdate = actor.IsDepartmentAdmin ? await _releases.GetCoreUpdateAsync(cancellationToken) : null;
				return View("ReleaseHistory", new ReleaseHistoryModel(filteredHistory, selected, product, variant, platform, category, month, actionsOnly, actor.IsDepartmentAdmin, coreUpdate, actionItems));
			}
			var view = await _guidance.GetWhatsNewAsync(Actor(), release, cancellationToken);
			if (view == null)
				return NotFound();
			return View(new HelpWhatsNewModel
			{
				Release = view,
				Releases = AcademyManifests.WhatsNew.Where(w => w.PublishedOn <= DateTime.UtcNow).ToList()
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> ReadRelease(string product, string variant, string platform, string release, long generation, CancellationToken cancellationToken, bool all = false)
		{
			if (!ReleaseNotesService.Enabled || !TryReleaseProduct(product, out var line))
				return NotFound();
			try
			{
				if (!await _releases.MarkReadAsync(Actor(), new(line, variant, platform), all ? null : release, generation, cancellationToken, all))
					return NotFound();
			}
			catch (ReleaseNoteConflictException)
			{
				return Conflict();
			}
			return RedirectToAction(nameof(WhatsNew), new { product, variant, platform, release });
		}

		private static bool TryReleaseProduct(string product, out ReleaseProduct line)
		{
			line = product switch
			{
				"core" => ReleaseProduct.Core, "omni" => ReleaseProduct.Omni, "relay" => ReleaseProduct.Relay, _ => (ReleaseProduct)(-1)
			};
			return Enum.IsDefined(line);
		}

	}
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Providers.Claims;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Models.ActivityPoints;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Packs → Activity points (Shifts SM9, R15; free): the annual service-credit report with CSV, the credit ledger with manual credits
	/// and reversals and an on-demand sync, the correction requests queue, the member's own points (while the program lets members see them),
	/// and the program editor with its LOSAP-style and custom presets (managers: Manage Activity Points or department admins). Every page 404s
	/// while the Shifts module or the Shifts.ActivityPoints flag is off. <see cref="IActivityPointsService"/> enforces every rule; this
	/// controller shapes pages. Every page that shows preset numbers carries the not-legal-advice notice.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ActivityPointsController : SecureBaseController
	{
		public const string ShellKey = "ActivityPointsShell";
		private const string MessageKey = "ActivityPointsMessage";
		private const string ErrorKey = "ActivityPointsError";
		private const string ErrorDetailsKey = "ActivityPointsErrorDetails";

		/// <summary>Credits per ledger page.</summary>
		public const int CreditsPageSize = 100;

		/// <summary>Blank category rows the program editor adds below the program's own.</summary>
		public const int BlankCategoryRows = 3;

		private readonly IActivityPointsService _points;
		private readonly IDepartmentsService _departments;
		private readonly IUserProfileService _profiles;
		private readonly ICalendarService _calendar;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ActivityPoints.ActivityPoints> _text;

		private ActivityPointsContext _context;

		public ActivityPointsController(IActivityPointsService points, IDepartmentsService departments, IUserProfileService profiles, ICalendarService calendar,
			IStringLocalizer<Resgrid.Localization.Areas.User.ActivityPoints.ActivityPoints> text)
		{
			_points = points;
			_departments = departments;
			_profiles = profiles;
			_calendar = calendar;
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
			_context = await _points.GetContextAsync(DepartmentId, UserId);
			if (_context == null || !_context.Enabled)
			{
				context.Result = NotFound();
				return;
			}

			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShellKey] = new ActivityPointsShellView
			{
				CanManage = _context.CanManage,
				CanSeeOwn = _context.CanSeeOwn,
				HasProgram = _context.HasProgram,
				PresetKey = _context.Program?.PresetKey,
				Message = isGet ? TempData?[MessageKey] as string : null,
				Error = isGet ? TempData?[ErrorKey] as string : null,
				ErrorDetails = isGet && TempData?[ErrorDetailsKey] is string details && !string.IsNullOrEmpty(details)
					? details.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList()
					: new List<string>()
			};

			var executed = await next();
			if (executed.Exception is ShiftPackException refused && !executed.ExceptionHandled)
			{
				executed.ExceptionHandled = true;
				if (refused.StatusCode == 404 && refused.Code == "PackDisabled")
					executed.Result = NotFound();
				else
				{
					Flash(error: ErrorText(refused), details: refused.Errors);
					executed.Result = RedirectToAction(nameof(Index));
				}
			}
		}

		private string L(string key) => _text[key].Value;

		private string Lookup(string key, string fallback)
		{
			var text = _text[key];
			return text == null || text.ResourceNotFound ? fallback : text.Value;
		}

		private void Flash(string message = null, string error = null, IEnumerable<string> details = null)
		{
			if (TempData == null) return;
			if (!string.IsNullOrWhiteSpace(message)) TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error)) TempData[ErrorKey] = error;
			var list = (details ?? Enumerable.Empty<string>()).Where(d => !string.IsNullOrWhiteSpace(d)).ToList();
			if (list.Count > 0) TempData[ErrorDetailsKey] = string.Join("\n", list);
		}

		/// <summary>A refusal as the reader reads it ("Error.{code}").</summary>
		internal string ErrorText(ShiftPackException ex) => Lookup("Error." + ex.Code, L("Error.Generic"));

		private ActivityPointsShellView Shell(string section)
		{
			var shell = ViewData[ShellKey] as ActivityPointsShellView ?? new ActivityPointsShellView();
			shell.Section = section;
			return shell;
		}

		private int YearOrCurrent(int? year) =>
			year.HasValue && year.Value >= ActivityPointsLimits.MinYear && year.Value <= ActivityPointsLimits.MaxYear ? year.Value : _context.CurrentYear;

		/// <summary>The current program year and the five before it, plus the one shown.</summary>
		public static List<int> YearOptions(int current, int shown) =>
			Enumerable.Range(0, 6).Select(i => current - i).Append(shown).Distinct().OrderByDescending(y => y).ToList();

		private async Task<List<KeyValuePair<string, string>>> MembersAsync()
		{
			var profiles = await _profiles.GetAllProfilesForDepartmentAsync(DepartmentId) ?? new Dictionary<string, UserProfile>();
			return ((await _departments.GetAllMembersForDepartmentAsync(DepartmentId)) ?? new List<DepartmentMember>())
				.Where(m => DepartmentMemberStateHelper.IsCurrentMember(m, DepartmentId))
				.Select(m => new KeyValuePair<string, string>(m.UserId,
					profiles.TryGetValue(m.UserId, out var profile) && !string.IsNullOrWhiteSpace(profile?.FullName?.AsFirstNameLastName) ? profile.FullName.AsFirstNameLastName : m.UserId))
				.GroupBy(m => m.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
				.OrderBy(m => m.Value, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		// ---------------------------------------------------------------- landing and report

		[HttpGet]
		public IActionResult Index()
		{
			if (_context.CanManage)
				return _context.HasProgram ? RedirectToAction(nameof(Report)) : RedirectToAction(nameof(Setup));
			if (_context.CanSeeOwn && _context.HasProgram)
				return RedirectToAction(nameof(Mine));
			ViewData["ActivityPointsSection"] = "Index";
			Shell("Index");
			return View();
		}

		[HttpGet]
		public async Task<IActionResult> Report(int? year, CancellationToken cancellationToken)
		{
			if (!_context.CanManage) return NotFound();
			if (!_context.HasProgram) return RedirectToAction(nameof(Setup));
			var shown = YearOrCurrent(year);
			Shell("Report");
			var report = await _points.GetReportAsync(DepartmentId, UserId, shown, true, cancellationToken);
			return View(new ActivityReportView { Report = report, Year = shown, Years = YearOptions(_context.CurrentYear, shown) });
		}

		[HttpGet]
		public async Task<IActionResult> ReportCsv(int? year, CancellationToken cancellationToken)
		{
			if (!_context.CanManage && !_context.CanSeeOwn) return NotFound();
			var shown = YearOrCurrent(year);
			var report = await _points.GetReportAsync(DepartmentId, UserId, shown, true, cancellationToken);
			var csv = ShiftPackReportDocuments.ActivityPointsCsv(report, CultureInfo.CurrentUICulture);
			return File(new UTF8Encoding(true).GetBytes(csv), "text/csv", $"service-credit-{shown.ToString(CultureInfo.InvariantCulture)}.csv");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Sync(int? year, string returnTo, CancellationToken cancellationToken)
		{
			if (!_context.CanManage) return NotFound();
			var shown = YearOrCurrent(year);
			try
			{
				var result = await _points.SyncAsync(DepartmentId, UserId, shown, cancellationToken);
				var message = string.Format(CultureInfo.CurrentCulture, L("SyncDoneFormat"), result.Added);
				if (result.LimitReached) message += " " + L("SyncLimitReached");
				if (result.NotRead.Count > 0) message += " " + L("SyncSourcesNotRead");
				Flash(message: message);
			}
			catch (ShiftPackException ex) { Flash(error: ErrorText(ex), details: ex.Errors); }
			return returnTo == "Credits" ? RedirectToAction(nameof(Credits), new { year = shown }) : RedirectToAction(nameof(Report), new { year = shown });
		}

		// ---------------------------------------------------------------- program

		[HttpGet]
		public async Task<IActionResult> Setup(string preset)
		{
			if (!_context.CanManage) return NotFound();
			Shell("Setup");
			var fromPreset = !string.IsNullOrWhiteSpace(preset) && ActivityPointsPresets.All.Contains(preset);
			var program = fromPreset
				? _points.BuildPreset(preset, _context.Program?.Name, CultureInfo.CurrentUICulture)
				: _context.Program ?? _points.BuildPreset(ActivityPointsPresets.Custom, null, CultureInfo.CurrentUICulture);
			var form = ToForm(program);
			form.Revision = _context.HasProgram ? _context.Revision : null;
			return View(await EditViewAsync(form, fromPreset));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Setup(ActivityProgramForm form)
		{
			if (!_context.CanManage) return NotFound();
			Shell("Setup");
			var (program, parseErrors) = ToProgram(form);
			if (parseErrors.Count > 0)
			{
				ModelState.AddModelError("", L("Error.InvalidSettings") + " " + string.Join(", ", parseErrors));
				return View(await EditViewAsync(form, false));
			}
			try
			{
				await _points.SaveProgramAsync(DepartmentId, UserId, program, form.Revision, IpAddressHelper.GetRequestIP(Request, true), Request.Headers["User-Agent"].ToString());
			}
			catch (ShiftPackException ex) when (ex.StatusCode == 400 || ex.StatusCode == 409)
			{
				ModelState.AddModelError("", ErrorText(ex) + (ex.Errors.Count > 0 ? " (" + string.Join(", ", ex.Errors) + ")" : string.Empty));
				return View(await EditViewAsync(form, false));
			}
			Flash(message: L("ProgramSaved"));
			return RedirectToAction(nameof(Setup));
		}

		private async Task<ActivityProgramEditView> EditViewAsync(ActivityProgramForm form, bool fromPreset)
		{
			while (form.Categories.Count(c => string.IsNullOrWhiteSpace(c.Key)) < BlankCategoryRows)
				form.Categories.Add(new ActivityCategoryForm { Enabled = true, Kind = (int)ActivityKinds.Other });
			var types = (await _calendar.GetAllCalendarItemTypesForDepartmentAsync(DepartmentId) ?? new List<CalendarItemType>())
				.Where(t => t != null).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(t => new KeyValuePair<int, string>(t.CalendarItemTypeId, t.Name)).ToList();
			return new ActivityProgramEditView { Form = form, IsNew = !_context.HasProgram, FromPreset = fromPreset, CalendarTypes = types };
		}

		/// <summary>The program as the form shows it (numbers invariant, tiers one per line).</summary>
		public static ActivityProgramForm ToForm(ActivityPointsProgram program)
		{
			program ??= new ActivityPointsProgram();
			return new ActivityProgramForm
			{
				Name = program.Name, YearStartMonth = program.YearStartMonth, AnnualThreshold = EditNumber(program.AnnualThreshold), MembersSeeOwnPoints = program.MembersSeeOwnPoints,
				PresetKey = program.PresetKey,
				Categories = (program.Categories ?? new List<ActivityPointsCategory>()).Where(c => c != null).Select(c => new ActivityCategoryForm
				{
					Key = c.Key, Name = c.Name, Kind = c.Kind, Unit = c.Unit, PointsPerUnit = EditNumber(c.PointsPerUnit), AnnualCap = c.AnnualCap.HasValue ? EditNumber(c.AnnualCap.Value) : null,
					Mode = c.Mode, Tiers = FormatTiers(c.PercentTiers), CalendarTypeIds = (c.CalendarTypeIds ?? new List<int>()).ToList(), Enabled = c.Enabled
				}).ToList()
			};
		}

		/// <summary>The posted form as a program, with the fields that are not numbers (codes "Field:key").</summary>
		public static (ActivityPointsProgram Program, List<string> Errors) ToProgram(ActivityProgramForm form)
		{
			form ??= new ActivityProgramForm();
			var errors = new List<string>();
			var program = new ActivityPointsProgram
			{
				Name = form.Name, YearStartMonth = form.YearStartMonth, MembersSeeOwnPoints = form.MembersSeeOwnPoints, PresetKey = form.PresetKey,
				Categories = new List<ActivityPointsCategory>()
			};
			if (TryNumber(form.AnnualThreshold, out var threshold)) program.AnnualThreshold = threshold;
			else errors.Add("AnnualThreshold");
			foreach (var row in form.Categories ?? new List<ActivityCategoryForm>())
			{
				if (row == null || row.Remove || string.IsNullOrWhiteSpace(row.Key) && string.IsNullOrWhiteSpace(row.Name)) continue;
				var category = new ActivityPointsCategory
				{
					Key = row.Key, Name = row.Name, Kind = row.Kind, Unit = row.Unit, Mode = row.Mode, Enabled = row.Enabled,
					CalendarTypeIds = (row.CalendarTypeIds ?? new List<int>()).ToList()
				};
				if (TryNumber(row.PointsPerUnit, out var points)) category.PointsPerUnit = points;
				else if (row.Mode != (int)ActivityPointsModes.PercentOfCalls || !string.IsNullOrWhiteSpace(row.PointsPerUnit)) errors.Add("CategoryPoints:" + row.Key);
				if (!string.IsNullOrWhiteSpace(row.AnnualCap))
				{
					if (TryNumber(row.AnnualCap, out var cap)) category.AnnualCap = cap;
					else errors.Add("CategoryCap:" + row.Key);
				}
				if (row.Mode == (int)ActivityPointsModes.PercentOfCalls)
				{
					var (tiers, ok) = ParseTiers(row.Tiers);
					category.PercentTiers = tiers;
					if (!ok) errors.Add("CategoryTiers:" + row.Key);
				}
				program.Categories.Add(category);
			}
			return (program, errors);
		}

		/// <summary>An editable number, invariant and lossless (every stored decimal place, no trailing zeros): reopening Setup and saving unchanged
		/// never rounds a stored value. Only report display rounds.</summary>
		public static string EditNumber(decimal value) => value.ToString("0." + new string('#', 28), CultureInfo.InvariantCulture);

		/// <summary>An invariant number; a lone decimal comma ("7,5") is read as a decimal point.</summary>
		public static bool TryNumber(string text, out decimal value)
		{
			value = 0m;
			if (string.IsNullOrWhiteSpace(text)) return false;
			var trimmed = text.Trim();
			if (!trimmed.Contains('.') && trimmed.Count(c => c == ',') == 1) trimmed = trimmed.Replace(',', '.');
			return decimal.TryParse(trimmed, NumberStyles.Number & ~NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value);
		}

		/// <summary>Tiers one per line: "department calls from; percent; points".</summary>
		public static string FormatTiers(IEnumerable<ActivityPointsTier> tiers) =>
			string.Join("\n", (tiers ?? Enumerable.Empty<ActivityPointsTier>()).Where(t => t != null)
				.Select(t => t.MinDepartmentCalls.ToString(CultureInfo.InvariantCulture) + "; " + EditNumber(t.MinPercent) + "; " + EditNumber(t.Points)));

		public static (List<ActivityPointsTier> Tiers, bool Ok) ParseTiers(string text)
		{
			var tiers = new List<ActivityPointsTier>();
			var ok = true;
			foreach (var raw in (text ?? string.Empty).Split('\n'))
			{
				var line = raw.Trim();
				if (line.Length == 0) continue;
				var parts = line.Split(new[] { ';', '|', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).ToArray();
				if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var calls)
					|| !TryNumber(parts[1], out var percent) || !TryNumber(parts[2], out var points))
				{
					ok = false;
					continue;
				}
				tiers.Add(new ActivityPointsTier { MinDepartmentCalls = calls, MinPercent = percent, Points = points });
			}
			return (tiers, ok);
		}

		// ---------------------------------------------------------------- ledger

		[HttpGet]
		public async Task<IActionResult> Credits(int? year, string member, string category, int? page)
		{
			if (!_context.CanManage && !_context.CanSeeOwn) return NotFound();
			if (!_context.CanManage) return RedirectToAction(nameof(Mine), new { year });
			Shell("Credits");
			var shown = YearOrCurrent(year);
			var number = Math.Max(1, page ?? 1);
			var credits = await _points.GetCreditsAsync(DepartmentId, UserId, shown, member, category, (number - 1) * CreditsPageSize, CreditsPageSize);
			return View(new ActivityCreditsView
			{
				Page = credits, Year = shown, Years = YearOptions(_context.CurrentYear, shown), MemberUserId = member, CategoryKey = category, Members = await MembersAsync(),
				Categories = _context.Program?.Categories ?? new List<ActivityPointsCategory>(), CanManage = true, TodayLocal = _context.TodayLocal, PageNumber = number,
				PageCount = Math.Max(1, (credits.Total + CreditsPageSize - 1) / CreditsPageSize)
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> ManualCredit(string userId, string categoryKey, string occurredOn, string quantity, string label, int? year)
		{
			if (!_context.CanManage) return NotFound();
			try
			{
				if (!DateTime.TryParseExact(occurredOn, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) throw new ShiftPackException(400, "InvalidDate");
				if (!TryNumber(quantity, out var amount)) throw new ShiftPackException(400, "InvalidQuantity");
				await _points.AddManualCreditAsync(DepartmentId, UserId,
					new ActivityManualCreditInput { UserId = userId, CategoryKey = categoryKey, OccurredOn = date, Quantity = amount, Label = label },
					IpAddressHelper.GetRequestIP(Request, true), Request.Headers["User-Agent"].ToString());
				Flash(message: L("CreditAdded"));
			}
			catch (ShiftPackException ex) when (ex.StatusCode != 404 || ex.Code != "PackDisabled") { Flash(error: ErrorText(ex)); }
			return RedirectToAction(nameof(Credits), new { year });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Reverse(string entryId, int? year, string member, string category)
		{
			if (!_context.CanManage) return NotFound();
			try
			{
				await _points.ReverseEntryAsync(DepartmentId, UserId, entryId, IpAddressHelper.GetRequestIP(Request, true), Request.Headers["User-Agent"].ToString());
				Flash(message: L("EntryReversed"));
			}
			catch (ShiftPackException ex) when (ex.StatusCode != 404 || ex.Code != "PackDisabled") { Flash(error: ErrorText(ex)); }
			return RedirectToAction(nameof(Credits), new { year, member, category });
		}

		// ---------------------------------------------------------------- corrections

		[HttpGet]
		public async Task<IActionResult> Corrections(bool? all)
		{
			if (!_context.CanManage) return _context.CanSeeOwn ? RedirectToAction(nameof(Mine)) : NotFound();
			Shell("Corrections");
			var pendingOnly = all != true;
			var items = await _points.GetCorrectionsAsync(DepartmentId, UserId, pendingOnly);
			return View(new ActivityCorrectionsView { Items = items, CanManage = true, PendingOnly = pendingOnly });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Decide(string correctionId, int revision, string decision)
		{
			if (!_context.CanManage) return NotFound();
			try
			{
				var approve = string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase);
				await _points.DecideCorrectionAsync(DepartmentId, UserId, correctionId, approve, revision, IpAddressHelper.GetRequestIP(Request, true),
					Request.Headers["User-Agent"].ToString());
				Flash(message: L(approve ? "CorrectionApproved" : "CorrectionDenied"));
			}
			catch (ShiftPackException ex) when (ex.StatusCode != 404 || ex.Code != "PackDisabled") { Flash(error: ErrorText(ex)); }
			return RedirectToAction(nameof(Corrections));
		}

		[HttpGet]
		public async Task<IActionResult> Mine(int? year, string correct, int? page)
		{
			if (!_context.CanSeeOwn) return NotFound();
			if (!_context.HasProgram) return RedirectToAction(nameof(Index));
			Shell("Mine");
			var shown = YearOrCurrent(year);
			// The member's own row (no sync: a member's page never writes; managers sync from the report or the ledger).
			var report = await _points.GetReportAsync(DepartmentId, UserId, shown, false);
			var me = report.Members.FirstOrDefault(m => string.Equals(m.UserId, UserId, StringComparison.OrdinalIgnoreCase));
			if (report.OwnOnly == false)
				report.Members = me == null ? new List<ActivityPointsMemberResult>() : new List<ActivityPointsMemberResult> { me };
			// The member's ledger a page at a time (newest first), like the managers' ledger; a dispute link keeps its page.
			var number = Math.Max(1, page ?? 1);
			var credits = await _points.GetCreditsAsync(DepartmentId, UserId, shown, UserId, null, (number - 1) * CreditsPageSize, CreditsPageSize);
			var corrections = await _points.GetCorrectionsAsync(DepartmentId, UserId, false, UserId);
			return View(new ActivityMineView
			{
				Report = report, Me = me, Credits = credits, Corrections = corrections, Categories = _context.Program?.Categories ?? new List<ActivityPointsCategory>(),
				Year = shown, Years = YearOptions(_context.CurrentYear, shown), TodayLocal = _context.TodayLocal, CorrectEntryId = correct, PageNumber = number,
				PageCount = Math.Max(1, (credits.Total + CreditsPageSize - 1) / CreditsPageSize)
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> RequestCorrection(string entryId, string categoryKey, string occurredOn, string quantity, string reason, int? year, int? page)
		{
			if (!_context.CanSeeOwn) return NotFound();
			try
			{
				var date = default(DateTime);
				if (!string.IsNullOrWhiteSpace(occurredOn) && !DateTime.TryParseExact(occurredOn, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
					throw new ShiftPackException(400, "InvalidDate");
				if (!TryNumber(quantity, out var amount)) throw new ShiftPackException(400, "InvalidQuantity");
				await _points.RequestCorrectionAsync(DepartmentId, UserId,
					new ActivityCorrectionInput { EntryId = entryId, CategoryKey = categoryKey, OccurredOn = date, Quantity = amount, Reason = reason });
				Flash(message: L("CorrectionRequested"));
			}
			catch (ShiftPackException ex) when (ex.StatusCode != 404 || ex.Code != "PackDisabled") { Flash(error: ErrorText(ex)); }
			return RedirectToAction(nameof(Mine), new { year, page });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Withdraw(string correctionId, int revision, int? year, int? page)
		{
			if (!_context.CanSeeOwn) return NotFound();
			try
			{
				await _points.WithdrawCorrectionAsync(DepartmentId, UserId, correctionId, revision);
				Flash(message: L("CorrectionWithdrawn"));
			}
			catch (ShiftPackException ex) when (ex.StatusCode != 404 || ex.Code != "PackDisabled") { Flash(error: ErrorText(ex)); }
			return RedirectToAction(nameof(Mine), new { year, page });
		}
	}
}

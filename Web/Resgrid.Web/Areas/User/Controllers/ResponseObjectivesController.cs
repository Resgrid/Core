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
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Providers.Claims;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Models.ResponseObjectives;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Packs → Response objectives (Shifts SM9, R19; free): the department's objective set (NFPA 1710- and 1720-style presets and a
	/// custom one, every value editable: metric, target time, target percent, staff minimum, call type, priority and group scope) and the report
	/// for a date range with CSV: calls in scope, calls measured, no data, the share that met the objective and the time at the target
	/// percentile. Department admins only; every page 404s while the Shifts module or the Shifts.ResponseObjectives flag is off. The report says
	/// how often each objective was met, never that the department complies; every page carries the not-legal-advice notice.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ResponseObjectivesController : SecureBaseController
	{
		public const string ShellKey = "ResponseObjectivesShell";
		private const string MessageKey = "ResponseObjectivesMessage";
		private const string ErrorKey = "ResponseObjectivesError";
		private const string ErrorDetailsKey = "ResponseObjectivesErrorDetails";
		private const string DateFormat = "yyyy-MM-dd";

		/// <summary>Blank objective rows the editor adds below the set's own.</summary>
		public const int BlankObjectiveRows = 2;

		/// <summary>The report's default range: the last 30 days.</summary>
		public const int DefaultRangeDays = 30;

		/// <summary>The target time an unused objective row starts with (one minute).</summary>
		public const int BlankObjectiveSeconds = 60;

		private readonly IResponseObjectivesService _objectives;
		private readonly ICallsService _calls;
		private readonly IDepartmentGroupsService _groups;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ResponseObjectives.ResponseObjectives> _text;

		private ResponseObjectivesContext _context;

		public ResponseObjectivesController(IResponseObjectivesService objectives, ICallsService calls, IDepartmentGroupsService groups,
			IStringLocalizer<Resgrid.Localization.Areas.User.ResponseObjectives.ResponseObjectives> text)
		{
			_objectives = objectives;
			_calls = calls;
			_groups = groups;
			_text = text;
		}

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			if (!SettingsHelper.IsShiftsEnabled())
			{
				context.Result = NotFound();
				return;
			}
			_context = await _objectives.GetContextAsync(DepartmentId, UserId);
			if (_context == null || !_context.Enabled)
			{
				context.Result = NotFound();
				return;
			}
			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShellKey] = new ResponseObjectivesShellView
			{
				HasSet = _context.Set != null,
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
				if (refused.StatusCode == 404 || refused.StatusCode == 403)
					executed.Result = NotFound();
				else
				{
					Flash(error: ErrorText(refused), details: refused.Errors);
					executed.Result = RedirectToAction(nameof(Settings));
				}
			}
		}

		private string L(string key) => _text[key].Value;

		private string Lookup(string key, string fallback)
		{
			var text = _text[key];
			return text == null || text.ResourceNotFound ? fallback : text.Value;
		}

		internal string ErrorText(ShiftPackException ex) => Lookup("Error." + ex.Code, L("Error.Generic"));

		private void Flash(string message = null, string error = null, IEnumerable<string> details = null)
		{
			if (TempData == null) return;
			if (!string.IsNullOrWhiteSpace(message)) TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error)) TempData[ErrorKey] = error;
			var list = (details ?? Enumerable.Empty<string>()).Where(d => !string.IsNullOrWhiteSpace(d)).ToList();
			if (list.Count > 0) TempData[ErrorDetailsKey] = string.Join("\n", list);
		}

		private void Shell(string section)
		{
			if (ViewData[ShellKey] is ResponseObjectivesShellView shell) shell.Section = section;
		}

		[HttpGet]
		public IActionResult Index() => _context.Set == null ? RedirectToAction(nameof(Settings)) : RedirectToAction(nameof(Report));

		// ---------------------------------------------------------------- report

		/// <summary>The department-local range from the query ("yyyy-MM-dd"), defaulting to the last 30 days ending today. Never throws: a default start
		/// that would fall before the first representable day is that day, and the service refuses the range (InvalidRange).</summary>
		public static (DateTime From, DateTime To) Range(string from, string to, DateTime todayLocal)
		{
			var end = DateTime.TryParseExact(to, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedTo) ? parsedTo.Date : todayLocal.Date;
			var start = DateTime.TryParseExact(from, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedFrom)
				? parsedFrom.Date
				: end >= DateTime.MinValue.AddDays(DefaultRangeDays - 1) ? end.AddDays(1 - DefaultRangeDays) : DateTime.MinValue.Date;
			return (start, end);
		}

		[HttpGet]
		public async Task<IActionResult> Report(string from, string to, CancellationToken cancellationToken)
		{
			if (_context.Set == null) return RedirectToAction(nameof(Settings));
			Shell("Report");
			var (start, end) = Range(from, to, _context.TodayLocal);
			var view = new ObjectivesReportView
			{
				From = start.ToString(DateFormat, CultureInfo.InvariantCulture), To = end.ToString(DateFormat, CultureInfo.InvariantCulture),
				Max = _context.TodayLocal.ToString(DateFormat, CultureInfo.InvariantCulture)
			};
			try
			{
				view.Report = await _objectives.GetReportAsync(DepartmentId, UserId, start, end, cancellationToken);
			}
			catch (ShiftPackException ex) when (ex.StatusCode == 400)
			{
				ModelState.AddModelError("", ErrorText(ex));
				view.Report = new ResponseObjectivesReport { From = start, To = end, SetName = _context.Set.Name, PresetKey = _context.Set.PresetKey };
			}
			return View(view);
		}

		[HttpGet]
		public async Task<IActionResult> ReportCsv(string from, string to, CancellationToken cancellationToken)
		{
			if (_context.Set == null) return NotFound();
			var (start, end) = Range(from, to, _context.TodayLocal);
			ResponseObjectivesReport report;
			try { report = await _objectives.GetReportAsync(DepartmentId, UserId, start, end, cancellationToken); }
			catch (ShiftPackException ex) when (ex.StatusCode == 400) { return BadRequest(ErrorText(ex)); }
			var csv = ShiftPackReportDocuments.ResponseObjectivesCsv(report, CultureInfo.CurrentUICulture);
			return File(new UTF8Encoding(true).GetBytes(csv), "text/csv", $"response-objectives-{start:yyyyMMdd}-{end:yyyyMMdd}.csv");
		}

		// ---------------------------------------------------------------- settings

		[HttpGet]
		public async Task<IActionResult> Settings(string preset)
		{
			Shell("Settings");
			var fromPreset = !string.IsNullOrWhiteSpace(preset) && ResponseObjectivePresets.All.Contains(preset);
			var set = fromPreset
				? _objectives.BuildPreset(preset, CultureInfo.CurrentUICulture)
				: _context.Set ?? _objectives.BuildPreset(ResponseObjectivePresets.Custom, CultureInfo.CurrentUICulture);
			var form = ToForm(set);
			form.Revision = _context.Set != null ? _context.Revision : null;
			return View(await EditViewAsync(form, fromPreset));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Settings(ObjectiveSetForm form)
		{
			Shell("Settings");
			var (set, parseErrors) = ToSet(form);
			if (parseErrors.Count > 0)
			{
				ModelState.AddModelError("", L("Error.InvalidSettings") + " " + string.Join(", ", parseErrors));
				return View(await EditViewAsync(form, false));
			}
			try
			{
				await _objectives.SaveSettingsAsync(DepartmentId, UserId, set, form.Revision, IpAddressHelper.GetRequestIP(Request, true), Request.Headers["User-Agent"].ToString());
			}
			catch (ShiftPackException ex) when (ex.StatusCode == 400 || ex.StatusCode == 409)
			{
				ModelState.AddModelError("", ErrorText(ex) + (ex.Errors.Count > 0 ? " (" + string.Join(", ", ex.Errors) + ")" : string.Empty));
				return View(await EditViewAsync(form, false));
			}
			Flash(message: L("SettingsSaved"));
			return RedirectToAction(nameof(Settings));
		}

		private async Task<ObjectiveSetEditView> EditViewAsync(ObjectiveSetForm form, bool fromPreset)
		{
			form ??= new ObjectiveSetForm();
			// Unused rows carry values the browser accepts (the time input has min="1"), so they never block Save; ToSet drops them.
			while (form.Objectives.Count(o => string.IsNullOrWhiteSpace(o.Key)) < BlankObjectiveRows)
				form.Objectives.Add(BlankObjectiveRow());
			var callTypes = ((await _calls.GetCallTypesForDepartmentAsync(DepartmentId)) ?? new List<CallType>())
				.Where(t => t != null && !string.IsNullOrWhiteSpace(t.Type)).Select(t => t.Type.Trim())
				.Concat(form.Objectives.SelectMany(o => o.CallTypes ?? new List<string>()))
				.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.CurrentCultureIgnoreCase).ToList();
			var priorities = ((await _calls.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId)) ?? new List<DepartmentCallPriority>())
				.Where(p => p != null && !p.IsDeleted).Select(p => new KeyValuePair<int, string>(p.DepartmentCallPriorityId, p.Name)).ToList();
			var groups = ((await _groups.GetAllGroupsForDepartmentAsync(DepartmentId)) ?? new List<DepartmentGroup>())
				.Where(g => g != null).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(g => new KeyValuePair<int, string>(g.DepartmentGroupId, g.Name)).ToList();

			// A saved priority or group that is no longer offered (a deleted priority, a removed group) stays as a selected option until the admin
			// removes it: dropping it on an unrelated save would widen the objective to every priority or group (an empty list means all).
			var savedPriorities = form.Objectives.SelectMany(o => o?.Priorities ?? new List<int>()).ToList();
			if (savedPriorities.Any(id => priorities.All(p => p.Key != id)))
			{
				// Deleted priorities keep their name (the full list includes them).
				var names = ((await _calls.GetCallPrioritiesForDepartmentAsync(DepartmentId)) ?? new List<DepartmentCallPriority>()).Where(p => p != null)
					.GroupBy(p => p.DepartmentCallPriorityId).ToDictionary(g => g.Key, g => g.First().Name);
				priorities = KeepSaved(priorities, savedPriorities,
					id => UnavailableOption(names.TryGetValue(id, out var name) ? name : null, id, _text, CultureInfo.CurrentUICulture));
			}
			groups = KeepSaved(groups, form.Objectives.SelectMany(o => o?.GroupIds ?? new List<int>()), id => UnavailableOption(null, id, _text, CultureInfo.CurrentUICulture));

			return new ObjectiveSetEditView
			{
				Form = form, IsNew = _context.Set == null, FromPreset = fromPreset, CallTypes = callTypes, Priorities = priorities, Groups = groups
			};
		}

		/// <summary>An unused objective row: values the browser's checks accept, so it never blocks Save (<see cref="ToSet"/> drops it).</summary>
		public static ObjectiveForm BlankObjectiveRow() => new ObjectiveForm { Enabled = true, TargetPercent = "90", Seconds = BlankObjectiveSeconds };

		/// <summary>The offered options followed by every saved id they lack (in id order), labelled by <paramref name="label"/>.</summary>
		public static List<KeyValuePair<int, string>> KeepSaved(List<KeyValuePair<int, string>> offered, IEnumerable<int> saved, Func<int, string> label)
		{
			var options = (offered ?? new List<KeyValuePair<int, string>>()).ToList();
			var known = new HashSet<int>(options.Select(o => o.Key));
			foreach (var id in (saved ?? Enumerable.Empty<int>()).Distinct().OrderBy(id => id))
				if (known.Add(id)) options.Add(new KeyValuePair<int, string>(id, label(id)));
			return options;
		}

		/// <summary>A saved choice the department no longer offers: its name (or "#id" when unknown) marked as no longer available.</summary>
		public static string UnavailableOption(string name, int id, IStringLocalizer text, CultureInfo culture)
		{
			var label = string.IsNullOrWhiteSpace(name) ? "#" + id.ToString(CultureInfo.InvariantCulture) : name.Trim();
			var format = text?["UnavailableOptionFormat"];
			return string.Format(culture, format == null || format.ResourceNotFound ? "{0} (no longer available)" : format.Value, label);
		}

		public static ObjectiveSetForm ToForm(ResponseObjectiveSet set)
		{
			set ??= new ResponseObjectiveSet();
			return new ObjectiveSetForm
			{
				Name = set.Name, PresetKey = set.PresetKey,
				Objectives = (set.Objectives ?? new List<ResponseObjective>()).Where(o => o != null).Select(o => new ObjectiveForm
				{
					Key = o.Key, Name = o.Name, Metric = o.Metric, Seconds = o.Seconds, TargetPercent = ActivityPointsController.EditNumber(o.TargetPercent),
					MinimumStaff = o.MinimumStaff, CallTypes = (o.CallTypes ?? new List<string>()).ToList(), Priorities = (o.Priorities ?? new List<int>()).ToList(),
					GroupIds = (o.GroupIds ?? new List<int>()).ToList(), Enabled = o.Enabled
				}).ToList()
			};
		}

		public static (ResponseObjectiveSet Set, List<string> Errors) ToSet(ObjectiveSetForm form)
		{
			form ??= new ObjectiveSetForm();
			var errors = new List<string>();
			var set = new ResponseObjectiveSet { Name = form.Name, PresetKey = form.PresetKey, Objectives = new List<ResponseObjective>() };
			foreach (var row in form.Objectives ?? new List<ObjectiveForm>())
			{
				if (row == null || row.Remove || string.IsNullOrWhiteSpace(row.Key) && string.IsNullOrWhiteSpace(row.Name)) continue;
				var objective = new ResponseObjective
				{
					Key = row.Key, Name = row.Name, Metric = row.Metric, Seconds = row.Seconds, MinimumStaff = row.MinimumStaff, Enabled = row.Enabled,
					CallTypes = (row.CallTypes ?? new List<string>()).ToList(), Priorities = (row.Priorities ?? new List<int>()).ToList(),
					GroupIds = (row.GroupIds ?? new List<int>()).ToList()
				};
				if (ActivityPointsController.TryNumber(row.TargetPercent, out var percent)) objective.TargetPercent = percent;
				else errors.Add("ObjectiveTarget:" + row.Key);
				set.Objectives.Add(objective);
			}
			return (set, errors);
		}
	}
}

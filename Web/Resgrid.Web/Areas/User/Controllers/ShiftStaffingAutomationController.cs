using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.Shifts;
using Resgrid.Web.Helpers;
using AuditEvent = Resgrid.Model.Events.AuditEvent;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Staffing Automation (shift-driven staffing, shifts plan §13, slice SA): a member's staffing follows the shift roster,
	/// set when each shift day they are on starts and again when it ends. Settings, a preview of the next 24 hours and the last 7 days
	/// of history. Department admins only, the same gate as Department Staffing Reset (SF-12: a supervisor gate would let every
	/// supervisor change every member's staffing).
	/// </summary>
	[Area("User")]
	[Authorize]
	public class ShiftStaffingAutomationController : SecureBaseController
	{
		public const int PreviewHours = 24;
		public const int HistoryDays = 7;

		private const string MessageKey = "ShiftStaffingAutomationMessage";

		private readonly IShiftStaffingAutomationService _automationService;
		private readonly IShiftsService _shiftsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly ICustomStateService _customStateService;
		private readonly IEventAggregator _eventAggregator;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Shifts.ShiftStaffingAutomation> _localizer;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.CustomStatuses.CustomStatuses> _statusLocalizer;

		public ShiftStaffingAutomationController(IShiftStaffingAutomationService automationService, IShiftsService shiftsService,
			IDepartmentsService departmentsService, ICustomStateService customStateService, IEventAggregator eventAggregator,
			IStringLocalizer<Resgrid.Localization.Areas.User.Shifts.ShiftStaffingAutomation> localizer,
			IStringLocalizer<Resgrid.Localization.Areas.User.CustomStatuses.CustomStatuses> statusLocalizer)
		{
			_automationService = automationService;
			_shiftsService = shiftsService;
			_departmentsService = departmentsService;
			_customStateService = customStateService;
			_eventAggregator = eventAggregator;
			_localizer = localizer;
			_statusLocalizer = statusLocalizer;
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Index(string tab = null, string userId = null, int? shiftId = null)
		{
			var (config, revision) = await _automationService.GetConfigWithRevisionAsync(DepartmentId);
			config = config ?? new ShiftStaffingAutomationConfig();
			var model = ShiftStaffingAutomationView.From(config);
			model.Revision = revision;

			// First visit (nothing stored yet): protect a member's own Unavailable and suggest a 4 hour holdover (§13.4); nothing is
			// stored until saved. A saved setting is always shown as saved, even one switched off with no holdover.
			if (revision == null)
			{
				model.ProtectedMeanings = new List<int> { (int)StaffingBaseTypes.Unavailable };
				model.HoldoverOn = true;
				model.HoldoverMaxMinutes = ShiftStaffingAutomationConfig.SuggestedHoldoverMinutes;
			}

			model.Tab = tab == ShiftStaffingAutomationView.PreviewTab || tab == ShiftStaffingAutomationView.HistoryTab ? tab : ShiftStaffingAutomationView.SettingsTab;
			model.HistoryUserId = String.IsNullOrWhiteSpace(userId) ? null : userId;
			model.HistoryShiftId = shiftId > 0 ? shiftId : null;
			model.Message = TempData?[MessageKey] as string;

			await FillAsync(model, config, true);
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Index(ShiftStaffingAutomationView model, CancellationToken cancellationToken)
		{
			if (model == null)
				return RedirectToAction("Index");

			var current = (await _automationService.GetConfigWithRevisionAsync(DepartmentId)).Config ?? new ShiftStaffingAutomationConfig();
			model.ShiftIds = model.ShiftIds ?? new List<int>();
			model.ProtectedMeanings = model.ProtectedMeanings ?? new List<int>();
			model.Tab = ShiftStaffingAutomationView.SettingsTab;

			// The Settings tab only: Preview and History are not shown with the form.
			await FillAsync(model, current, false);
			Validate(model, current);

			if (!ModelState.IsValid)
				return View(model);

			var before = current.CloneJsonToString();
			var saved = await _automationService.SaveConfigAsync(DepartmentId, model.ToConfig(), model.Revision, cancellationToken);

			// Changed since this page was loaded (another admin, a shift's own checkbox): nothing is saved, so that change is kept. The
			// posted revision stays on the form until the page is reloaded.
			if (saved == null)
			{
				ModelState.AddModelError(String.Empty, _localizer["ChangedSinceLoaded"]);
				return View(model);
			}

			_eventAggregator.SendMessage<AuditEvent>(new AuditEvent
			{
				DepartmentId = DepartmentId,
				UserId = UserId,
				Type = AuditLogTypes.DepartmentSettingsChanged,
				Successful = true,
				Before = before,
				After = saved.CloneJsonToString(),
				IpAddress = IpAddressHelper.GetRequestIP(Request, true),
				ServerName = Environment.MachineName,
				UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}"
			});

			TempData[MessageKey] = _localizer["Saved"].Value;
			return RedirectToAction("Index");
		}

		private void Validate(ShiftStaffingAutomationView model, ShiftStaffingAutomationConfig current)
		{
			if (model.StartLeadMinutes < 0 || model.StartLeadMinutes > ShiftStaffingAutomationConfig.MaxLeadMinutes)
				ModelState.AddModelError(nameof(model.StartLeadMinutes), String.Format(_localizer["LeadMinutesInvalid"].Value, ShiftStaffingAutomationConfig.MaxLeadMinutes));

			if (model.EndLagMinutes < 0 || model.EndLagMinutes > ShiftStaffingAutomationConfig.MaxLeadMinutes)
				ModelState.AddModelError(nameof(model.EndLagMinutes), String.Format(_localizer["LagMinutesInvalid"].Value, ShiftStaffingAutomationConfig.MaxLeadMinutes));

			if (model.HoldoverOn && (model.HoldoverMaxMinutes < 1 || model.HoldoverMaxMinutes > ShiftStaffingAutomationConfig.MaxHoldoverMinutes))
				ModelState.AddModelError(nameof(model.HoldoverMaxMinutes), String.Format(_localizer["HoldoverMinutesInvalid"].Value, ShiftStaffingAutomationConfig.MaxHoldoverMinutes));

			// Static crews alone are a valid choice: "only the shifts ticked below" with none ticked covers just the static shifts.
			if (model.Enabled && model.SelectedShiftsOnly && !model.IncludeStaticShifts && !model.ShiftIds.Any(id => model.Shifts.Any(s => s.ShiftId == id)))
				ModelState.AddModelError(nameof(model.ShiftIds), _localizer["ChooseShifts"]);

			// A target must be offered, or be the one already saved (kept as its own entry, so saving the page never changes it).
			if (!IsAllowedTarget(model.StartTargets, model.StartTarget, current.GetStartTarget()))
				ModelState.AddModelError(nameof(model.StartTarget), _localizer["TargetInvalid"]);

			if (!IsAllowedTarget(model.EndTargets, model.EndTarget, current.GetEndTarget()))
				ModelState.AddModelError(nameof(model.EndTarget), _localizer["TargetInvalid"]);
		}

		private static bool IsAllowedTarget(List<SelectListItem> options, string value, string saved)
		{
			if (String.IsNullOrWhiteSpace(value))
				return false;

			value = value.Trim();
			return String.Equals(value, saved, StringComparison.Ordinal) || (options ?? new List<SelectListItem>()).Any(x => x.Group != null && x.Value == value);
		}

		/// <summary>The pickers, shift and meaning lists, conflict warnings and (with <paramref name="withTabs"/>) the selected Preview or History tab.</summary>
		private async Task FillAsync(ShiftStaffingAutomationView model, ShiftStaffingAutomationConfig saved, bool withTabs)
		{
			var staffingSet = await _customStateService.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId);

			model.StartTargets = await BuildTargetOptionsAsync(staffingSet, saved.GetStartTarget(), model.StartTarget, ShiftStaffingAutomationConfig.DefaultStartTarget);
			model.EndTargets = await BuildTargetOptionsAsync(staffingSet, saved.GetEndTarget(), model.EndTarget, ShiftStaffingAutomationConfig.DefaultEndTarget);
			model.StartTarget = model.StartTargets.FirstOrDefault(x => x.Selected)?.Value ?? model.StartTarget;
			model.EndTarget = model.EndTargets.FirstOrDefault(x => x.Selected)?.Value ?? model.EndTarget;
			model.StartTargetWarning = await TargetWarningAsync(model.StartTarget);
			model.EndTargetWarning = await TargetWarningAsync(model.EndTarget);

			var shifts = await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>();
			model.Shifts = shifts.Where(x => x != null)
				.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(x => new ShiftStaffingAutomationShiftOption { ShiftId = x.ShiftId, Name = x.Name, Selected = model.ShiftIds.Contains(x.ShiftId) })
				.ToList();

			model.Meanings = new List<ShiftStaffingAutomationMeaningOption>();
			foreach (StaffingBaseTypes meaning in Enum.GetValues(typeof(StaffingBaseTypes)))
			{
				if (meaning == StaffingBaseTypes.None)
					continue;

				var selected = model.ProtectedMeanings.Contains((int)meaning);
				if (selected || (await _customStateService.ResolvePersonnelStaffingAsync(DepartmentId, meaning)).HasValue)
					model.Meanings.Add(new ShiftStaffingAutomationMeaningOption { Meaning = (int)meaning, Name = MeaningName(meaning), Selected = selected });
			}

			var conflicts = await _automationService.GetConflictsAsync(DepartmentId) ?? new ShiftStaffingAutomationConflicts();
			model.DepartmentStaffingResetOn = conflicts.DepartmentStaffingResetOn;
			model.MemberStaffingSchedules = conflicts.MemberStaffingSchedules;

			if (withTabs)
				await FillTabsAsync(model);
		}

		/// <summary>Only the tab on screen: the Preview is computed for the Preview tab, the History read for the History tab.</summary>
		private async Task FillTabsAsync(ShiftStaffingAutomationView model)
		{
			if (model.Tab == ShiftStaffingAutomationView.PreviewTab)
				await FillPreviewAsync(model);
			else if (model.Tab == ShiftStaffingAutomationView.HistoryTab)
				await FillHistoryAsync(model);
		}

		private async Task FillPreviewAsync(ShiftStaffingAutomationView model)
		{
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var names = await GetNamesAsync();
			var staffingNames = await GetStaffingNamesAsync();
			var now = DateTime.UtcNow;

			var preview = await _automationService.PreviewAsync(DepartmentId, now, TimeSpan.FromHours(PreviewHours)) ?? new List<ShiftStaffingPreviewItem>();
			model.Preview = preview.Select(x => new ShiftStaffingPreviewRow
			{
				Due = FormatDateTime(x.DueUtc, department),
				Member = NameFor(names, x.UserId),
				Shift = x.ShiftName,
				IsStart = x.IsStart,
				Staffing = x.TargetStaffing.HasValue ? StaffingName(staffingNames, x.TargetStaffing.Value) : _localizer["TargetSetsNobodyShort"].Value,
				Outcome = OutcomeText(x.ExpectedOutcome, true),
				WillChange = x.ExpectedOutcome == ShiftDutyStaffingOutcomes.Applied
			}).ToList();
		}

		private async Task FillHistoryAsync(ShiftStaffingAutomationView model)
		{
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var names = await GetNamesAsync();
			var now = DateTime.UtcNow;
			var from = now.AddDays(-HistoryDays);
			var to = now.AddDays(1);

			// The member and shift filters run in the query, before its row limit; the pickers list every member and shift of the period.
			var history = await _automationService.GetHistoryAsync(DepartmentId, from, to, userId: model.HistoryUserId, shiftId: model.HistoryShiftId)
				?? new List<ShiftDutyStaffingChange>();
			var (memberIds, shiftIds) = await _automationService.GetHistoryFiltersAsync(DepartmentId, from, to);
			var shiftNames = model.Shifts.ToDictionary(x => x.ShiftId, x => x.Name);

			model.HistoryMembers = (memberIds ?? new List<string>()).Where(x => x != null).Distinct(StringComparer.OrdinalIgnoreCase)
				.Select(x => new SelectListItem(NameFor(names, x), x, String.Equals(x, model.HistoryUserId, StringComparison.OrdinalIgnoreCase)))
				.OrderBy(x => x.Text, StringComparer.CurrentCultureIgnoreCase).ToList();
			model.HistoryShifts = (shiftIds ?? new List<int>()).Distinct()
				.Select(x => new SelectListItem(ShiftName(shiftNames, x), x.ToString(CultureInfo.InvariantCulture), x == model.HistoryShiftId))
				.OrderBy(x => x.Text, StringComparer.CurrentCultureIgnoreCase).ToList();

			model.History = history
				.Select(x => new ShiftStaffingHistoryRow
				{
					Window = $"{FormatDateTime(x.WindowStartsOnUtc, department)} – {FormatDateTime(x.WindowEndsOnUtc, department)}",
					Member = NameFor(names, x.UserId),
					Shift = ShiftName(shiftNames, x.ShiftId),
					StartOutcome = OutcomeText((ShiftDutyStaffingOutcomes)x.StartOutcome, false),
					StartAt = x.StartedOnUtc.HasValue ? FormatDateTime(x.StartedOnUtc.Value, department) : null,
					StartApplied = x.StartOutcome == (int)ShiftDutyStaffingOutcomes.Applied,
					EndOutcome = EndText(x, department),
					EndAt = x.EndedOnUtc.HasValue ? FormatDateTime(x.EndedOnUtc.Value, department) : null,
					EndApplied = x.EndOutcome == (int)ShiftDutyStaffingOutcomes.Applied
				}).ToList();
		}

		private string EndText(ShiftDutyStaffingChange row, Department department)
		{
			if (row.EndOutcome == null || row.EndOutcome == (int)ShiftDutyStaffingOutcomes.Pending)
			{
				if (row.DeferredSinceUtc.HasValue)
					return String.Format(_localizer["HistoryWaitingSince"].Value, FormatDateTime(row.DeferredSinceUtc.Value, department));

				return _localizer["HistoryOpen"].Value;
			}

			return OutcomeText((ShiftDutyStaffingOutcomes)row.EndOutcome.Value, false);
		}

		private string OutcomeText(ShiftDutyStaffingOutcomes outcome, bool preview)
		{
			var key = (preview ? "Preview." : "Outcome.") + outcome;
			var text = _localizer[key];

			if (text.ResourceNotFound && preview)
				text = _localizer["Outcome." + outcome];

			return text.ResourceNotFound ? outcome.ToString() : text.Value;
		}

		/// <summary>
		/// A target picker: staffing meanings ("b{n}") that resolve for the department, then its staffing levels. A saved value no
		/// longer offered stays as its own entry so saving the page never changes it.
		/// </summary>
		private async Task<List<SelectListItem>> BuildTargetOptionsAsync(CustomState staffingSet, string saved, string posted, string defaultValue)
		{
			var meaningGroup = new SelectListGroup { Name = _localizer["TargetMeaningGroup"] };
			var levelGroup = new SelectListGroup { Name = _localizer["TargetLevelGroup"] };
			var items = new List<SelectListItem>();

			foreach (StaffingBaseTypes meaning in Enum.GetValues(typeof(StaffingBaseTypes)))
			{
				if (meaning != StaffingBaseTypes.None && (await _customStateService.ResolvePersonnelStaffingAsync(DepartmentId, meaning)).HasValue)
					items.Add(new SelectListItem { Value = StatusMatch.BaseTypeToken((int)meaning), Text = MeaningName(meaning), Group = meaningGroup });
			}

			var levels = staffingSet != null
				? staffingSet.GetActiveDetails().Select(x => (Value: x.CustomStateDetailId.ToString(CultureInfo.InvariantCulture), Text: x.DisplayText()))
				: (_customStateService.GetDefaultPersonStaffings() ?? new List<CustomStateDetail>()).Select(x => (Value: x.CustomStateDetailId.ToString(CultureInfo.InvariantCulture), Text: x.DisplayText()));

			items.AddRange(levels.Select(x => new SelectListItem { Value = x.Value, Text = x.Text, Group = levelGroup }));

			if (!String.IsNullOrWhiteSpace(saved) && items.All(x => x.Value != saved.Trim()))
			{
				var meaning = StatusMatch.BaseTypeOf(saved);
				var name = meaning.HasValue && Enum.IsDefined(typeof(StaffingBaseTypes), meaning.Value) ? MeaningName((StaffingBaseTypes)meaning.Value) : saved.Trim();
				items.Add(new SelectListItem { Value = saved.Trim(), Text = String.Format(_localizer["TargetSavedOption"].Value, name) });
			}

			var selected = !String.IsNullOrWhiteSpace(posted) ? posted.Trim()
				: !String.IsNullOrWhiteSpace(saved) ? saved.Trim()
				: items.Any(x => x.Value == defaultValue) ? defaultValue : items.FirstOrDefault()?.Value;

			foreach (var item in items)
				item.Selected = item.Value == selected;

			return items;
		}

		/// <summary>"Sets nobody" under a picker whose choice resolves to no staffing level (the change would record NoTarget).</summary>
		private async Task<string> TargetWarningAsync(string target)
		{
			if (String.IsNullOrWhiteSpace(target))
				return null;

			return (await _customStateService.ResolveStaffingResetAsync(DepartmentId, target)).HasValue ? null : _localizer["TargetSetsNobody"].Value;
		}

		private string MeaningName(StaffingBaseTypes meaning)
		{
			var name = _statusLocalizer?["Staffing" + meaning];
			return name == null || name.ResourceNotFound ? meaning.ToString() : name.Value;
		}

		private async Task<Dictionary<int, string>> GetStaffingNamesAsync()
		{
			var names = new Dictionary<int, string>();
			var staffingSet = await _customStateService.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId);
			var details = staffingSet?.Details ?? _customStateService.GetDefaultPersonStaffings() ?? new List<CustomStateDetail>();

			foreach (var detail in details.Where(x => x != null))
				names.TryAdd(detail.CustomStateDetailId, detail.DisplayText());

			return names;
		}

		private static string StaffingName(Dictionary<int, string> names, int staffing) =>
			names.TryGetValue(staffing, out var name) && !String.IsNullOrWhiteSpace(name) ? name : staffing.ToString(CultureInfo.InvariantCulture);

		private async Task<Dictionary<string, string>> GetNamesAsync()
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			foreach (var name in await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
			{
				if (name != null && !String.IsNullOrWhiteSpace(name.UserId))
					names.TryAdd(name.UserId, name.Name);
			}

			return names;
		}

		private string NameFor(Dictionary<string, string> names, string userId) =>
			userId != null && names.TryGetValue(userId, out var name) && !String.IsNullOrWhiteSpace(name) ? name : _localizer["UnknownMember"].Value;

		private static string ShiftName(Dictionary<int, string> names, int shiftId) =>
			names.TryGetValue(shiftId, out var name) && !String.IsNullOrWhiteSpace(name) ? name : $"#{shiftId}";

		internal static string FormatDateTime(DateTime utc, Department department)
		{
			var local = DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department);
			return local.ToString(department?.Use24HourTime == true ? "ddd MM/dd HH:mm" : "ddd MM/dd h:mm tt", CultureInfo.CurrentUICulture);
		}
	}
}

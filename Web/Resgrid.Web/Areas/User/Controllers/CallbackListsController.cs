using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Hiring;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.CallbackLists;
using Resgrid.Web.Areas.User.Models.ShiftCallbacks;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Callbacks → Ranking lists (Workforce Pro SM6 Hiring Assistant, shifts plan §4.11): the department's ranking lists, the list
	/// editor with the neutral presets, a list's ranking now with its members, tiers, exemptions, manual moves, resets and the hash-chained
	/// charge ledger with corrections, the replay of a vacancy's snapshots, the fill and equalization metrics, and every member's own picklist
	/// (My lists). Every page 404s while the Shifts module, the Shifts.Vacancies flag, Workforce.Pro or Workforce.HiringAssistant is off.
	/// Managers (Manage Callback Lists, department admins always) read lists while offered and change them while licensed and seated; a lapse
	/// leaves them read-only. <see cref="ICallbackListService"/> enforces every rule; this controller shapes pages and maps its refusals.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class CallbackListsController : SecureBaseController
	{
		public const string ShellKey = "CallbackListsShell";
		public const string MessageKey = "CallbackListsMessage";
		public const string ErrorKey = "CallbackListsError";

		/// <summary>Ledger rows per page.</summary>
		public const int ChargesPageSize = 50;

		/// <summary>The offer history rows My lists shows.</summary>
		public const int HistoryRows = 50;

		private readonly ICallbackListService _lists;
		private readonly IHiringMetricsService _metrics;
		private readonly IVacancyService _vacancies;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IDepartmentsService _departments;
		private readonly IShiftsService _shifts;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.CallbackLists.CallbackLists> _text;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftCallbacks.ShiftCallbacks> _callbacks;

		private CallbackListAccess _access;
		private Department _department;
		private Dictionary<string, string> _names;
		private Dictionary<int, string> _shiftNames;

		public CallbackListsController(ICallbackListService lists, IHiringMetricsService metrics, IVacancyService vacancies, IWorkforceProAccessService workforcePro,
			IDepartmentsService departments, IShiftsService shifts, IDepartmentGroupsService groups, IPersonnelRolesService roles,
			IStringLocalizer<Resgrid.Localization.Areas.User.CallbackLists.CallbackLists> text,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftCallbacks.ShiftCallbacks> callbacks)
		{
			_lists = lists;
			_metrics = metrics;
			_vacancies = vacancies;
			_workforcePro = workforcePro;
			_departments = departments;
			_shifts = shifts;
			_groups = groups;
			_roles = roles;
			_text = text;
			_callbacks = callbacks;
		}

		// ---------------------------------------------------------------- request plumbing

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			if (!SettingsHelper.IsShiftsEnabled() || !await _vacancies.IsEnabledAsync(DepartmentId) ||
			    !await WorkforceProRequestGate.IsOfferedAsync(HttpContext, _workforcePro, DepartmentId))
			{
				context.Result = NotFound();
				return;
			}

			_access = await _lists.GetAccessAsync(DepartmentId, UserId);
			if (_access == null || !_access.Offered || !_access.IsMember)
			{
				context.Result = NotFound();
				return;
			}

			var vacancyAccess = await _vacancies.GetAccessAsync(DepartmentId, UserId);
			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShiftCallbacksController.ShellKey] = new CallbacksShellView
			{
				CanManage = vacancyAccess?.CanManageAny == true,
				CanManageDepartment = vacancyAccess?.CanManageDepartment == true,
				ListsOffered = true,
				CanViewLists = _access.CanView,
				Message = isGet ? TempData?[MessageKey] as string : null,
				Error = isGet ? TempData?[ErrorKey] as string : null
			};
			ViewData[ShellKey] = new CallbackListsShellView
			{
				ReadOnly = _access.IsReadOnly && _access.HasPermission,
				SeatMissing = _access.Licensed && _access.HasPermission && !_access.HoldsSeat,
				IsDepartmentAdmin = _access.IsDepartmentAdmin
			};

			await next();
		}

		private string L(string key) => _text[key].Value;

		private string L(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, _text[key].Value, args);

		private string Lookup(string key, string fallback)
		{
			var text = _text[key];
			return text == null || text.ResourceNotFound ? fallback : text.Value;
		}

		private string CallbacksLookup(string key, string fallback)
		{
			var text = _callbacks[key];
			return text == null || text.ResourceNotFound ? fallback : text.Value;
		}

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null)
				return;
			if (!string.IsNullOrWhiteSpace(message))
				TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error))
				TempData[ErrorKey] = error;
		}

		/// <summary>
		/// An error on the page being rendered now. <see cref="Flash"/> is for a redirect: the shell already took TempData before the action
		/// ran, so a flash read by a view returned directly would only show on the next page.
		/// </summary>
		private void ShowError(string error)
		{
			if (string.IsNullOrWhiteSpace(error))
				return;
			if (ViewData[ShiftCallbacksController.ShellKey] is CallbacksShellView shell)
				shell.Error = error;
			else
				ViewData[ShiftCallbacksController.ShellKey] = new CallbacksShellView { ListsOffered = true, Error = error };
		}

		/// <summary>The localization key of a refusal.</summary>
		public static string ErrorKeyFor(HiringErrors error) => "Error." + error;

		/// <summary>The localization key of a policy validation code.</summary>
		public static string PolicyErrorKeyFor(CallbackPolicyErrors error) => "PolicyError." + error;

		private string ErrorText(HiringErrors error) => Lookup(ErrorKeyFor(error), L("Error.NotAllowed"));

		/// <summary>A refusal as text: the SM5 vacancy refusal, every policy code, or the Hiring Assistant code.</summary>
		private string ErrorText<T>(HiringOutcome<T> outcome)
		{
			if (outcome == null)
				return L("Error.NotFound");
			if (outcome.Error == HiringErrors.Vacancy)
				return CallbacksLookup("Error." + outcome.VacancyError, L("Error.NotAllowed"));
			if (outcome.Error == HiringErrors.InvalidPolicy && outcome.PolicyErrors != null && outcome.PolicyErrors.Count > 0)
				return string.Join(" ", PolicyErrorTexts(outcome.PolicyErrors));
			return ErrorText(outcome.Error);
		}

		private List<string> PolicyErrorTexts(IEnumerable<CallbackPolicyErrors> errors) =>
			(errors ?? Enumerable.Empty<CallbackPolicyErrors>()).Distinct().Select(e => Lookup(PolicyErrorKeyFor(e), L("Error.InvalidPolicy"))).ToList();

		private VacancyActor Actor => new VacancyActor(UserId, IpAddressHelper.GetRequestIP(Request, true), Request?.Headers["User-Agent"].ToString());

		private async Task<Department> DepartmentAsync() => _department ??= await _departments.GetDepartmentByIdAsync(DepartmentId, false);

		private async Task<Dictionary<string, string>> NamesAsync()
		{
			if (_names != null)
				return _names;
			_names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var name in await _departments.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
				if (name != null && !string.IsNullOrWhiteSpace(name.UserId))
					_names.TryAdd(name.UserId, name.Name);
			return _names;
		}

		private string NameFor(string userId) =>
			string.IsNullOrWhiteSpace(userId) ? string.Empty : _names != null && _names.TryGetValue(userId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : L("UnknownMember");

		private async Task<Dictionary<int, string>> ShiftNamesAsync()
		{
			if (_shiftNames != null)
				return _shiftNames;
			_shiftNames = new Dictionary<int, string>();
			foreach (var shift in await _shifts.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>())
				if (shift != null)
					_shiftNames[shift.ShiftId] = shift.Name;
			return _shiftNames;
		}

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private string FormatInstant(DateTime? utc) => ShiftCallbacksController.FormatInstant(utc, _department);

		/// <summary>A date only (seniority dates, period starts), department-local for instants.</summary>
		private string FormatDate(DateTime? value, bool isInstant)
		{
			if (!value.HasValue || value.Value == default)
				return string.Empty;
			var date = isInstant ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc).TimeConverter(_department) : value.Value;
			return date.ToString("d", CultureInfo.CurrentCulture);
		}

		public static string FormatHours(decimal hours) => hours.ToString("0.##", CultureInfo.CurrentCulture);

		private static string FormatSignedHours(decimal hours) => (hours > 0 ? "+" : string.Empty) + FormatHours(hours);

		private string EnumText<T>(string prefix, int value) where T : struct, Enum =>
			Enum.IsDefined(typeof(T), value) ? Lookup(prefix + "." + (T)(object)value, ((T)(object)value).ToString()) : value.ToString(CultureInfo.InvariantCulture);

		private string FlagsText<T>(string prefix, int value, string none) where T : struct, Enum
		{
			var names = new List<string>();
			foreach (var flag in Enum.GetValues(typeof(T)).Cast<T>())
			{
				var bit = Convert.ToInt32(flag, CultureInfo.InvariantCulture);
				if (bit != 0 && (value & bit) == bit)
					names.Add(L(prefix + "." + flag));
			}
			return names.Count == 0 ? none : string.Join(", ", names);
		}

		private string FillKindsText(int value) => FlagsText<CallbackFillKinds>("FillKind", value, L("None"));

		private static int Flags(IEnumerable<int> values) => (values ?? Enumerable.Empty<int>()).Where(v => v > 0).Aggregate(0, (all, v) => all | v);

		private List<CallbackChoice> EnumChoices<T>(string prefix, int selected, Func<T, bool> include = null) where T : struct, Enum =>
			Enum.GetValues(typeof(T)).Cast<T>().Where(v => include == null || include(v))
				.Select(v => new CallbackChoice(Convert.ToInt32(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture), L(prefix + "." + v),
					Convert.ToInt32(v, CultureInfo.InvariantCulture) == selected)).ToList();

		private List<CallbackChoice> FlagChoices<T>(string prefix, int value) where T : struct, Enum =>
			Enum.GetValues(typeof(T)).Cast<T>().Where(v => Convert.ToInt32(v, CultureInfo.InvariantCulture) != 0)
				.Select(v =>
				{
					var bit = Convert.ToInt32(v, CultureInfo.InvariantCulture);
					return new CallbackChoice(bit.ToString(CultureInfo.InvariantCulture), L(prefix + "." + v), (value & bit) == bit);
				}).ToList();

		/// <summary>The reason code of a ledger row as text (its enum depends on the row's kind).</summary>
		private string ReasonText(CallbackListCharge charge)
		{
			if (charge?.ReasonCode == null || charge.ReasonCode.Value == 0)
				return string.Empty;
			var code = charge.ReasonCode.Value;
			switch ((CallbackChargeKinds)charge.Kind)
			{
				case CallbackChargeKinds.Skipped:
					return Enum.IsDefined(typeof(VacancySkipReasons), code) ? CallbacksLookup("Skip." + (VacancySkipReasons)code, ((VacancySkipReasons)code).ToString()) : code.ToString(CultureInfo.InvariantCulture);
				case CallbackChargeKinds.Bypassed:
				case CallbackChargeKinds.ManualMove:
					return EnumText<CallbackOverrideReasons>("OverrideReason", code);
				case CallbackChargeKinds.Reset:
					return EnumText<CallbackResetReasons>("ResetReason", code);
				case CallbackChargeKinds.Correction:
					return EnumText<CallbackCorrectionReasons>("CorrectionReason", code);
				case CallbackChargeKinds.Placed:
					return EnumText<CallbackNewMemberPlacements>("Placement", code);
				default:
					return code.ToString(CultureInfo.InvariantCulture);
			}
		}

		private CallbackChargeRow ChargeRowFor(CallbackChargeView view, bool allowCorrection)
		{
			var c = view.Charge;
			var kind = (CallbackChargeKinds)c.Kind;
			var isCorrection = kind == CallbackChargeKinds.Correction;
			var reason = ReasonText(c);
			if (kind == CallbackChargeKinds.ManualMove && c.SortValue.HasValue)
				reason = L("MovedTo", c.SortValue.Value) + (string.IsNullOrEmpty(reason) ? string.Empty : " · " + reason);
			return new CallbackChargeRow
			{
				Id = c.CallbackListChargeId,
				Sequence = c.Sequence,
				When = FormatInstant(c.OccurredUtc),
				Kind = EnumText<CallbackChargeKinds>("ChargeKind", c.Kind),
				Member = string.IsNullOrWhiteSpace(c.UserId) ? string.Empty : view.MemberName ?? NameFor(c.UserId),
				Hours = c.Hours == 0m ? string.Empty : isCorrection ? FormatSignedHours(c.Hours) : FormatHours(c.Hours),
				Moves = c.Moves,
				Reason = reason,
				Flags = c.Flags == 0 ? string.Empty : FlagsText<CallbackChargeFlags>("Flag", c.Flags, string.Empty),
				Actor = string.IsNullOrWhiteSpace(c.ActorUserId) ? L("SystemActor") : view.ActorName ?? NameFor(c.ActorUserId),
				VacancyId = c.StaffingVacancyId,
				CorrectsChargeId = c.CorrectsChargeId,
				IsCorrected = view.IsCorrected,
				IsVoided = view.IsVoided,
				IsCorrection = isCorrection,
				CanCorrect = allowCorrection && _access.CanManage && !isCorrection && kind != CallbackChargeKinds.Reset && !string.IsNullOrWhiteSpace(c.UserId) &&
				             !Same(c.UserId, UserId) && !view.IsVoided,
				Hash = string.IsNullOrEmpty(c.Hash) ? string.Empty : c.Hash.Substring(0, Math.Min(12, c.Hash.Length))
			};
		}

		private List<CallbackChoice> CorrectionReasonChoices() =>
			EnumChoices<CallbackCorrectionReasons>("CorrectionReason", -1, r => r != CallbackCorrectionReasons.None);

		private CallbackLineRow LineRowFor(CallbackListLine line) => new CallbackLineRow
		{
			Position = line.Position,
			UserId = line.UserId,
			Name = string.IsNullOrWhiteSpace(line.Name) ? NameFor(line.UserId) : line.Name,
			Tier = line.Tier,
			Hours = FormatHours(line.Hours),
			ChargedHours = FormatHours(line.ChargedHours),
			WorkedHours = FormatHours(line.WorkedHours),
			SeniorityDate = FormatDate(line.SeniorityDate, false),
			SeniorityPosition = line.SeniorityPosition.HasValue && line.SeniorityPosition.Value > 0 ? line.SeniorityPosition.Value.ToString(CultureInfo.CurrentCulture) : string.Empty,
			RankName = line.RankName ?? string.Empty,
			LastCharged = FormatInstant(line.LastChargedOn),
			IsExempt = line.IsExempt,
			ExemptReason = line.IsExempt && line.ExemptReasonCode != 0 ? EnumText<CallbackExemptReasons>("ExemptReason", line.ExemptReasonCode) : string.Empty,
			IsIneligible = line.IsIneligible
		};

		/// <summary>Back to a list's page after a change (or the index when the list is gone).</summary>
		private IActionResult BackToList(int id) => id > 0 ? RedirectToAction(nameof(Details), new { id }) : RedirectToAction(nameof(Index));

		/// <summary>A write refused before the service is asked (read-only, no seat, no permission).</summary>
		private IActionResult RefuseWrite(int id)
		{
			Flash(error: ErrorText(_access.ManageRefusal == HiringErrors.None ? HiringErrors.NotAllowed : _access.ManageRefusal));
			return BackToList(id);
		}

		// ---------------------------------------------------------------- the lists

		[HttpGet]
		public async Task<IActionResult> Index(bool archived = false)
		{
			if (!_access.CanView)
				return RedirectToAction(nameof(MyLists));

			await DepartmentAsync();
			var outcome = await _lists.GetListsAsync(DepartmentId, UserId, archived);
			if (!outcome.Succeeded)
			{
				Flash(error: ErrorText(outcome));
				return RedirectToAction(nameof(MyLists));
			}

			var model = new CallbackListsIndexView { Archived = archived, CanManage = _access.CanManage };
			foreach (var summary in outcome.Value ?? new List<CallbackListSummary>())
			{
				// The archived read carries the active lists too: each page shows only its own.
				if (summary?.List == null || summary.List.IsActive == archived)
					continue;
				var policy = summary.Policy ?? CallbackListPolicy.FromJson(summary.List.Policy);
				model.Lists.Add(new CallbackListRow
				{
					Id = summary.List.CallbackListId,
					Name = summary.List.Name,
					Priority = summary.List.Priority,
					StyleName = EnumText<CallbackListStyles>("Style", policy.Style),
					FillKinds = FillKindsText(policy.FillKinds),
					ModeName = EnumText<VacancyCampaignModes>("CampaignMode", policy.CampaignMode),
					Members = summary.Members,
					Exempt = summary.Exempt,
					ShiftName = string.IsNullOrWhiteSpace(summary.ShiftName) ? L("AnyShift") : summary.ShiftName,
					LastCharged = FormatInstant(summary.LastChargedOn),
					IsActive = summary.List.IsActive
				});
			}
			return View(model);
		}

		// ---------------------------------------------------------------- the editor

		[HttpGet]
		public async Task<IActionResult> New(string preset)
		{
			if (!_access.CanView)
				return NotFound();
			if (!_access.CanManage)
				return RefuseWrite(0);

			var chosen = string.IsNullOrWhiteSpace(preset)
				? null
				: (_lists.GetPresets() ?? new List<CallbackListPreset>()).FirstOrDefault(p => string.Equals(p.Key, preset, StringComparison.OrdinalIgnoreCase));
			var form = FormFor(chosen?.Policy ?? new CallbackListPolicy());
			form.PresetKey = chosen?.Key;
			if (chosen != null)
				form.Name = Lookup("Preset." + chosen.Key + ".Name", chosen.Key);
			return View("Edit", await EditViewAsync(form, null));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[ActionName("New")]
		public async Task<IActionResult> NewPost(CallbackListForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanView)
				return NotFound();
			form ??= new CallbackListForm();
			form.CallbackListId = 0;
			form.Version = 0;
			return await SaveAsync(form, cancellationToken);
		}

		[HttpGet]
		public async Task<IActionResult> Edit(int id, CancellationToken cancellationToken)
		{
			if (!_access.CanView)
				return NotFound();
			if (!_access.CanManage)
				return RefuseWrite(id);
			var outcome = await _lists.GetListAsync(DepartmentId, id, UserId, cancellationToken);
			if (!outcome.Succeeded || outcome.Value?.List == null)
				return outcome.Error == HiringErrors.NotFound ? NotFound() : RefuseWrite(0);

			var list = outcome.Value.List;
			var form = FormFor(outcome.Value.Policy ?? CallbackListPolicy.FromJson(list.Policy));
			form.CallbackListId = list.CallbackListId;
			form.Version = list.Version;
			form.Name = list.Name;
			form.Priority = list.Priority;
			form.ShiftId = list.ShiftId;
			return View("Edit", await EditViewAsync(form, null));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[ActionName("Edit")]
		public async Task<IActionResult> EditPost(int id, CallbackListForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanView)
				return NotFound();
			form ??= new CallbackListForm();
			form.CallbackListId = id;
			return await SaveAsync(form, cancellationToken);
		}

		private async Task<IActionResult> SaveAsync(CallbackListForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanManage)
				return RefuseWrite(form.CallbackListId);
			// A value that did not bind (ShiftId=abc) leaves the field at its default: saving it would clear the stored value. "Any shift" posts
			// an empty value, which binds to null without an error.
			if (!ModelState.IsValid)
				return View("Edit", await EditViewAsync(form, BindingErrorTexts()));

			var input = new CallbackListInput
			{
				CallbackListId = form.CallbackListId,
				Version = form.Version,
				Name = form.Name,
				Priority = form.Priority,
				ShiftId = form.ShiftId > 0 ? form.ShiftId : null,
				Policy = PolicyFrom(form),
				PresetKey = form.PresetKey
			};
			var outcome = await _lists.SaveListAsync(DepartmentId, input, Actor, cancellationToken);
			if (!outcome.Succeeded)
			{
				var errors = outcome.Error == HiringErrors.InvalidPolicy && outcome.PolicyErrors?.Count > 0
					? PolicyErrorTexts(outcome.PolicyErrors)
					: new List<string> { ErrorText(outcome) };
				return View("Edit", await EditViewAsync(form, errors));
			}
			Flash(form.CallbackListId > 0 ? L("ListSaved") : L("ListCreated"));
			return RedirectToAction(nameof(Details), new { id = outcome.Value.CallbackListId });
		}

		/// <summary>One localized line per form field whose posted value did not bind.</summary>
		private List<string> BindingErrorTexts() =>
			ModelState.Where(e => e.Value?.Errors?.Count > 0).Select(e => FieldLabelKey(e.Key)).Distinct(StringComparer.Ordinal)
				.Select(key => L("Error.InvalidValue", Lookup(key, key.StartsWith("Field.", StringComparison.Ordinal) ? key.Substring(6) : key))).ToList();

		/// <summary>
		/// The editor label key of a model-state key: the form property it names ("Fallback[0].Kind" is the fallback steps), ShiftId is
		/// "Field.Shift", and a key naming no property is the list itself.
		/// </summary>
		public static string FieldLabelKey(string modelStateKey)
		{
			var key = modelStateKey ?? string.Empty;
			if (key.StartsWith("form.", StringComparison.OrdinalIgnoreCase))
				key = key.Substring(5);
			var end = key.IndexOfAny(new[] { '.', '[' });
			if (end >= 0)
				key = key.Substring(0, end);
			if (key.Length == 0)
				return "Field.List";
			return key == nameof(CallbackListForm.ShiftId) ? "Field.Shift" : "Field." + key;
		}

		/// <summary>The editor's fields from a policy.</summary>
		public static CallbackListForm FormFor(CallbackListPolicy policy)
		{
			policy ??= new CallbackListPolicy();
			var form = new CallbackListForm
			{
				Style = policy.Style,
				SeedSource = policy.SeedSource,
				RankFirst = policy.RankFirst,
				FillKinds = Bits(policy.FillKinds),
				RoleIds = (policy.RoleIds ?? new List<int>()).ToArray(),
				GroupIds = (policy.GroupIds ?? new List<int>()).ToArray(),
				LaborClassKinds = (policy.LaborClassKinds ?? new List<int>()).ToArray(),
				ProbationDays = policy.ProbationDays,
				UseTiers = policy.UseTiers,
				HoursBasis = policy.HoursBasis,
				MoveIf = Bits(policy.MoveIf),
				AcceptedHours = policy.AcceptedHours,
				DeclinedHours = policy.DeclinedHours,
				NoAnswerHours = policy.NoAnswerHours,
				ContactErrorHours = policy.ContactErrorHours,
				ForcedHireHours = policy.ForcedHireHours,
				ResetSchedule = policy.ResetSchedule,
				ResetMonth = policy.ResetMonth,
				ResetKeepsOrder = policy.ResetKeepsOrder,
				NewMemberPlacement = policy.NewMemberPlacement,
				MandatoryListId = policy.MandatoryListId,
				EscalationMode = policy.EscalationMode,
				EscalationLeadHours = policy.EscalationLeadHours,
				AutoStart = Bits(policy.AutoStart),
				CampaignMode = policy.CampaignMode,
				PostingMinutes = policy.PostingMinutes
			};
			form.Fallback = (policy.Fallback ?? new List<CallbackFallbackStep>()).Where(s => s != null)
				.Select(s => new CallbackFallbackForm { Kind = s.Kind, CallbackListId = s.CallbackListId }).ToList();
			return form;
		}

		private static int[] Bits(int value)
		{
			var bits = new List<int>();
			for (var bit = 1; bit > 0 && bit <= value; bit <<= 1)
				if ((value & bit) != 0)
					bits.Add(bit);
			return bits.ToArray();
		}

		/// <summary>The policy the editor posted (the service validates it).</summary>
		public static CallbackListPolicy PolicyFrom(CallbackListForm form)
		{
			form ??= new CallbackListForm();
			return new CallbackListPolicy
			{
				Style = form.Style,
				SeedSource = form.SeedSource,
				RankFirst = form.RankFirst,
				FillKinds = Flags(form.FillKinds),
				RoleIds = (form.RoleIds ?? Array.Empty<int>()).Where(i => i > 0).Distinct().ToList(),
				GroupIds = (form.GroupIds ?? Array.Empty<int>()).Where(i => i > 0).Distinct().ToList(),
				LaborClassKinds = (form.LaborClassKinds ?? Array.Empty<int>()).Where(i => i >= 0).Distinct().ToList(),
				ProbationDays = form.ProbationDays,
				UseTiers = form.UseTiers,
				HoursBasis = form.HoursBasis,
				MoveIf = Flags(form.MoveIf),
				AcceptedHours = form.AcceptedHours,
				DeclinedHours = form.DeclinedHours,
				NoAnswerHours = form.NoAnswerHours,
				ContactErrorHours = form.ContactErrorHours,
				ForcedHireHours = form.ForcedHireHours,
				ResetSchedule = form.ResetSchedule,
				ResetMonth = form.ResetMonth,
				ResetKeepsOrder = form.ResetKeepsOrder,
				NewMemberPlacement = form.NewMemberPlacement,
				Fallback = (form.Fallback ?? new List<CallbackFallbackForm>()).Where(s => s?.Kind != null && s.Kind.Value >= 0)
					.Select(s => new CallbackFallbackStep
					{
						Kind = s.Kind.Value,
						CallbackListId = s.Kind.Value == (int)CallbackFallbackKinds.NextList && s.CallbackListId > 0 ? s.CallbackListId : null
					}).ToList(),
				MandatoryListId = form.MandatoryListId > 0 ? form.MandatoryListId : null,
				EscalationMode = form.EscalationMode,
				EscalationLeadHours = form.EscalationLeadHours,
				AutoStart = Flags(form.AutoStart),
				CampaignMode = form.CampaignMode,
				PostingMinutes = form.PostingMinutes
			};
		}

		private async Task<CallbackListEditView> EditViewAsync(CallbackListForm form, List<string> errors)
		{
			form ??= new CallbackListForm();
			var model = new CallbackListEditView
			{
				Form = form,
				Errors = errors ?? new List<string>(),
				MaxFallbackSteps = CallbackListPolicyRules.MaxFallbackSteps,
				MaxEscalationLeadHours = CallbackListPolicyRules.MaxEscalationLeadHours,
				MinPostingMinutes = CallbackListPolicyRules.MinPostingMinutes,
				MaxPostingMinutes = CallbackListPolicyRules.MaxPostingMinutes,
				MaxProbationDays = CallbackListPolicyRules.MaxProbationDays
			};

			foreach (var preset in _lists.GetPresets() ?? new List<CallbackListPreset>())
				model.Presets.Add(new CallbackHelpChoice
				{
					Value = preset.Key,
					Text = Lookup("Preset." + preset.Key + ".Name", preset.Key),
					Help = Lookup("Preset." + preset.Key + ".Help", string.Empty),
					Selected = string.Equals(preset.Key, form.PresetKey, StringComparison.OrdinalIgnoreCase)
				});

			foreach (var style in Enum.GetValues(typeof(CallbackListStyles)).Cast<CallbackListStyles>())
				model.Styles.Add(new CallbackHelpChoice
				{
					Value = ((int)style).ToString(CultureInfo.InvariantCulture),
					Text = L("Style." + style),
					Help = L("StyleHelp." + style),
					Selected = form.Style == (int)style
				});

			model.Seeds = EnumChoices<CallbackSeedSources>("Seed", form.SeedSource);
			var fill = Flags(form.FillKinds);
			model.FillKinds = FlagChoices<CallbackFillKinds>("FillKind", fill);
			model.HoursBases = EnumChoices<CallbackHoursBases>("HoursBasis", form.HoursBasis);
			model.MoveIf = FlagChoices<CallbackMoveOutcomes>("MoveIf", Flags(form.MoveIf));
			model.HoursCharges = EnumChoices<CallbackHoursCharges>("HoursCharge", -1);
			model.Resets = EnumChoices<CallbackResetSchedules>("Reset", form.ResetSchedule);
			var months = CultureInfo.CurrentUICulture.DateTimeFormat.MonthNames;
			for (var m = 1; m <= 12; m++)
				model.Months.Add(new CallbackChoice(m.ToString(CultureInfo.InvariantCulture), months[m - 1], form.ResetMonth == m));
			model.Placements = EnumChoices<CallbackNewMemberPlacements>("Placement", form.NewMemberPlacement);
			model.FallbackKinds = EnumChoices<CallbackFallbackKinds>("Fallback", -1);
			model.EscalationModes = EnumChoices<CallbackEscalationModes>("Escalation", form.EscalationMode);
			model.AutoStart = FlagChoices<CallbackAutoStartSources>("AutoStart", Flags(form.AutoStart));
			model.CampaignModes = EnumChoices<VacancyCampaignModes>("CampaignMode", form.CampaignMode, m => m != VacancyCampaignModes.FirstValidAccept);
			model.LaborClasses = Enum.GetValues(typeof(Resgrid.Model.MemberLaborClassKinds)).Cast<Resgrid.Model.MemberLaborClassKinds>()
				.Select(k => new CallbackChoice(((int)k).ToString(CultureInfo.InvariantCulture), L("LaborClass." + k),
					(form.LaborClassKinds ?? Array.Empty<int>()).Contains((int)k))).ToList();

			var roles = new HashSet<int>(form.RoleIds ?? Array.Empty<int>());
			foreach (var role in (await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>()).Where(r => r != null)
			         .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
				model.Roles.Add(new CallbackChoice(role.PersonnelRoleId.ToString(CultureInfo.InvariantCulture), role.Name, roles.Contains(role.PersonnelRoleId)));
			var groups = new HashSet<int>(form.GroupIds ?? Array.Empty<int>());
			foreach (var group in (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).Where(g => g != null)
			         .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
				model.Groups.Add(new CallbackChoice(group.DepartmentGroupId.ToString(CultureInfo.InvariantCulture), group.Name, groups.Contains(group.DepartmentGroupId)));
			foreach (var shift in (await ShiftNamesAsync()).OrderBy(s => s.Value, StringComparer.CurrentCultureIgnoreCase))
				model.Shifts.Add(new CallbackChoice(shift.Key.ToString(CultureInfo.InvariantCulture), shift.Value, form.ShiftId == shift.Key));

			// The active lists, plus an archived one the policy still names (the mandatory list or a fallback step): left out, its select would
			// fall back to "none" and an unrelated save would clear the stored choice.
			var referenced = new HashSet<int>((form.Fallback ?? new List<CallbackFallbackForm>()).Where(f => f?.CallbackListId > 0).Select(f => f.CallbackListId.Value));
			if (form.MandatoryListId > 0)
				referenced.Add(form.MandatoryListId.Value);
			var lists = await _lists.GetListsAsync(DepartmentId, UserId, true);
			if (lists.Succeeded)
				foreach (var summary in (lists.Value ?? new List<CallbackListSummary>()).Where(s => s?.List != null && s.List.CallbackListId != form.CallbackListId &&
					         (s.List.IsActive || referenced.Contains(s.List.CallbackListId))))
					model.OtherLists.Add(new CallbackChoice(summary.List.CallbackListId.ToString(CultureInfo.InvariantCulture),
						summary.List.IsActive ? summary.List.Name : L("ArchivedListName", summary.List.Name)));

			// Always offer every fallback slot: posted steps first, then empty ones.
			while (form.Fallback.Count < model.MaxFallbackSteps)
				form.Fallback.Add(new CallbackFallbackForm());
			return model;
		}

		// ---------------------------------------------------------------- one list

		[HttpGet]
		public async Task<IActionResult> Details(int id, CancellationToken cancellationToken)
		{
			if (!_access.CanView)
				return NotFound();
			var outcome = await _lists.GetListAsync(DepartmentId, id, UserId, cancellationToken);
			if (!outcome.Succeeded || outcome.Value?.List == null)
			{
				if (outcome.Error == HiringErrors.NotFound)
					return NotFound();
				Flash(error: ErrorText(outcome));
				return RedirectToAction(nameof(Index));
			}

			var department = await DepartmentAsync();
			await NamesAsync();
			var detail = outcome.Value;
			var list = detail.List;
			var policy = detail.Policy ?? CallbackListPolicy.FromJson(list.Policy);
			var shifts = await ShiftNamesAsync();
			var model = new CallbackListDetailView
			{
				Id = list.CallbackListId,
				Name = list.Name,
				Version = list.Version,
				Priority = list.Priority,
				IsActive = list.IsActive,
				StyleName = EnumText<CallbackListStyles>("Style", policy.Style),
				FillKinds = FillKindsText(policy.FillKinds),
				ShiftName = list.ShiftId.HasValue && shifts.TryGetValue(list.ShiftId.Value, out var shiftName) ? shiftName : L("AnyShift"),
				PeriodStarted = FormatInstant(detail.PeriodStartedOn),
				NextReset = FormatInstant(list.NextResetOnUtc),
				LastReset = FormatInstant(list.LastResetOn),
				CanManage = _access.CanManage,
				CanMove = _access.CanManage && list.IsActive &&
				          (policy.Style == (int)CallbackListStyles.Rotating || policy.Style == (int)CallbackListStyles.Static),
				ShowWorked = policy.Style == (int)CallbackListStyles.HoursBased && policy.HoursBasis == (int)CallbackHoursBases.ChargedPlusWorked,
				Policy = await PolicySummaryAsync(policy),
				ChainVerified = detail.Chain?.Verified == true,
				ChainBroken = detail.Chain?.IsBroken == true,
				ChainSequence = detail.Chain?.IsBroken == true ? detail.Chain.BrokenAtSequence ?? detail.Chain.Sequence : detail.Chain?.Sequence ?? 0,
				ChainVerifiedOn = FormatInstant(detail.Chain?.VerifiedOn)
			};
			foreach (var line in detail.Ranking)
				model.Ranking.Add(LineRowFor(line));
			foreach (var line in detail.Others)
				model.Others.Add(LineRowFor(line));
			model.Recent = new CallbackChargesTableView
			{
				ListId = list.CallbackListId,
				ReturnTo = nameof(Details),
				Rows = (detail.Recent ?? new List<CallbackChargeView>()).Where(v => v?.Charge != null).Select(v => ChargeRowFor(v, true)).ToList(),
				CorrectionReasons = CorrectionReasonChoices()
			};
			return View(model);
		}

		/// <summary>The policy as label and value lines for the list page.</summary>
		private async Task<List<KeyValuePair<string, string>>> PolicySummaryAsync(CallbackListPolicy policy)
		{
			var lines = new List<KeyValuePair<string, string>>();
			void Add(string label, string value) => lines.Add(new KeyValuePair<string, string>(L(label), value));

			Add("Field.Style", EnumText<CallbackListStyles>("Style", policy.Style));
			Add("Field.SeedSource", EnumText<CallbackSeedSources>("Seed", policy.SeedSource) + (policy.RankFirst ? " · " + L("Field.RankFirst") : string.Empty));
			Add("Field.FillKinds", FillKindsText(policy.FillKinds));

			var roleNames = (await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>()).Where(r => r != null)
				.ToDictionary(r => r.PersonnelRoleId, r => r.Name);
			var groupNames = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).Where(g => g != null)
				.ToDictionary(g => g.DepartmentGroupId, g => g.Name);
			string Names(IEnumerable<int> ids, Dictionary<int, string> names) =>
				ids == null || !ids.Any() ? L("Any") : string.Join(", ", ids.Select(i => names.TryGetValue(i, out var n) ? n : "#" + i.ToString(CultureInfo.InvariantCulture)));
			Add("Field.RoleIds", Names(policy.RoleIds, roleNames));
			Add("Field.GroupIds", Names(policy.GroupIds, groupNames));
			Add("Field.LaborClassKinds", policy.LaborClassKinds == null || policy.LaborClassKinds.Count == 0
				? L("Any")
				: string.Join(", ", policy.LaborClassKinds.Select(k => EnumText<Resgrid.Model.MemberLaborClassKinds>("LaborClass", k))));
			Add("Field.ProbationDays", policy.ProbationDays > 0 ? L("DaysValue", policy.ProbationDays) : L("None"));
			Add("Field.UseTiers", policy.UseTiers ? L("Yes") : L("No"));
			if (policy.Style == (int)CallbackListStyles.HoursBased)
				Add("Field.HoursBasis", EnumText<CallbackHoursBases>("HoursBasis", policy.HoursBasis));
			Add("Field.MoveIf", FlagsText<CallbackMoveOutcomes>("MoveIf", policy.MoveIf, L("None")));
			Add("Field.AcceptedHours", EnumText<CallbackHoursCharges>("HoursCharge", policy.AcceptedHours));
			Add("Field.DeclinedHours", EnumText<CallbackHoursCharges>("HoursCharge", policy.DeclinedHours));
			Add("Field.NoAnswerHours", EnumText<CallbackHoursCharges>("HoursCharge", policy.NoAnswerHours));
			Add("Field.ContactErrorHours", EnumText<CallbackHoursCharges>("HoursCharge", policy.ContactErrorHours));
			Add("Field.ForcedHireHours", EnumText<CallbackHoursCharges>("HoursCharge", policy.ForcedHireHours));
			var reset = EnumText<CallbackResetSchedules>("Reset", policy.ResetSchedule);
			if (policy.ResetSchedule == (int)CallbackResetSchedules.Yearly && policy.ResetMonth >= 1 && policy.ResetMonth <= 12)
				reset += " · " + CultureInfo.CurrentUICulture.DateTimeFormat.MonthNames[policy.ResetMonth - 1];
			if (policy.ResetSchedule != (int)CallbackResetSchedules.Never && policy.ResetKeepsOrder)
				reset += " · " + L("Field.ResetKeepsOrder");
			Add("Field.ResetSchedule", reset);
			Add("Field.NewMemberPlacement", EnumText<CallbackNewMemberPlacements>("Placement", policy.NewMemberPlacement));

			var listNames = new Dictionary<int, string>();
			var lists = await _lists.GetListsAsync(DepartmentId, UserId, true);
			if (lists.Succeeded)
				foreach (var summary in (lists.Value ?? new List<CallbackListSummary>()).Where(s => s?.List != null))
					listNames[summary.List.CallbackListId] = summary.List.Name;
			string ListName(int? id) => !id.HasValue ? string.Empty : listNames.TryGetValue(id.Value, out var n) ? n : L("ListNumber", id.Value);
			var steps = (policy.Fallback ?? new List<CallbackFallbackStep>()).Where(s => s != null)
				.Select(s => s.Kind == (int)CallbackFallbackKinds.NextList ? L("FallbackTo", ListName(s.CallbackListId)) : EnumText<CallbackFallbackKinds>("Fallback", s.Kind))
				.ToList();
			Add("Field.Fallback", steps.Count == 0 ? L("None") : string.Join(" → ", steps));
			Add("Field.MandatoryListId", policy.MandatoryListId.HasValue ? ListName(policy.MandatoryListId) : L("ThisList"));
			var escalation = EnumText<CallbackEscalationModes>("Escalation", policy.EscalationMode);
			if (policy.EscalationMode != (int)CallbackEscalationModes.None)
				escalation += " · " + L("LeadHoursValue", policy.EscalationLeadHours);
			Add("Field.EscalationMode", escalation);
			Add("Field.AutoStart", FlagsText<CallbackAutoStartSources>("AutoStart", policy.AutoStart, L("None")));
			var mode = EnumText<VacancyCampaignModes>("CampaignMode", policy.CampaignMode);
			if (policy.CampaignMode == (int)VacancyCampaignModes.Posting)
				mode += " · " + L("MinutesValue", policy.PostingMinutes);
			Add("Field.CampaignMode", mode);
			return lines;
		}

		[HttpGet]
		public async Task<IActionResult> Member(int id, string userId, CancellationToken cancellationToken)
		{
			if (!_access.CanView || string.IsNullOrWhiteSpace(userId))
				return NotFound();
			var outcome = await _lists.GetListAsync(DepartmentId, id, UserId, cancellationToken);
			if (!outcome.Succeeded || outcome.Value?.List == null)
				return NotFound();
			var detail = outcome.Value;
			var line = detail.Ranking.FirstOrDefault(l => Same(l.UserId, userId)) ?? detail.Others.FirstOrDefault(l => Same(l.UserId, userId));
			if (line == null)
				return NotFound();

			await DepartmentAsync();
			await NamesAsync();
			var policy = detail.Policy ?? CallbackListPolicy.FromJson(detail.List.Policy);
			var model = new CallbackMemberView
			{
				ListId = detail.List.CallbackListId,
				ListName = detail.List.Name,
				Line = LineRowFor(line),
				ExemptReasonCode = line.IsExempt ? line.ExemptReasonCode : 0,
				CanManage = _access.CanManage && !line.IsIneligible,
				CanMove = _access.CanManage && detail.List.IsActive && !line.IsIneligible &&
				          (policy.Style == (int)CallbackListStyles.Rotating || policy.Style == (int)CallbackListStyles.Static),
				UseTiers = policy.UseTiers,
				MaxTier = CallbackListPolicyRules.MaxTier,
				Members = detail.Ranking.Count + detail.Others.Count(o => !o.IsIneligible),
				ExemptReasons = EnumChoices<CallbackExemptReasons>("ExemptReason", line.IsExempt ? line.ExemptReasonCode : -1, r => r != CallbackExemptReasons.None),
				OverrideReasons = EnumChoices<CallbackOverrideReasons>("OverrideReason", -1, r => r != CallbackOverrideReasons.None)
			};
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SetMember(int id, string memberUserId, int tier, bool exempt, int exemptReason, CancellationToken cancellationToken)
		{
			if (!_access.CanView)
				return NotFound();
			if (!_access.CanManage)
				return RefuseWrite(id);
			var outcome = await _lists.SetMemberAsync(DepartmentId, id, memberUserId, tier <= 0 ? 1 : tier, exempt, exempt ? exemptReason : 0, Actor, cancellationToken);
			if (!outcome.Succeeded)
			{
				Flash(error: ErrorText(outcome));
				return RedirectToAction(nameof(Member), new { id, userId = memberUserId });
			}
			await NamesAsync();
			Flash(L("MemberSaved", NameFor(memberUserId)));
			return RedirectToAction(nameof(Details), new { id });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Move(int id, string memberUserId, int position, int reason, CancellationToken cancellationToken)
		{
			if (!_access.CanView)
				return NotFound();
			if (!_access.CanManage)
				return RefuseWrite(id);
			var outcome = await _lists.MoveMemberAsync(DepartmentId, id, memberUserId, position, reason, Actor, cancellationToken);
			if (!outcome.Succeeded)
			{
				Flash(error: ErrorText(outcome));
				return RedirectToAction(nameof(Member), new { id, userId = memberUserId });
			}
			await NamesAsync();
			Flash(L("MemberMoved", NameFor(memberUserId), position));
			return RedirectToAction(nameof(Details), new { id });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Reset(int id, CancellationToken cancellationToken)
		{
			if (!_access.CanView)
				return NotFound();
			if (!_access.CanManage)
				return RefuseWrite(id);
			var outcome = await _lists.ResetListAsync(DepartmentId, id, Actor, cancellationToken);
			if (outcome.Succeeded)
				Flash(L("ListReset"));
			else
				Flash(error: ErrorText(outcome));
			return BackToList(id);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SetActive(int id, bool active, CancellationToken cancellationToken)
		{
			if (!_access.CanView)
				return NotFound();
			if (!_access.CanManage)
				return RefuseWrite(id);
			var outcome = await _lists.SetActiveAsync(DepartmentId, id, active, Actor, cancellationToken);
			if (outcome.Succeeded)
				Flash(active ? L("ListRestored") : L("ListArchived"));
			else
				Flash(error: ErrorText(outcome));
			return BackToList(id);
		}

		/// <summary>"1,5" or "1.5" (department culture or invariant) as a decimal; null when neither parses.</summary>
		public static decimal? ParseHours(string value)
		{
			var text = (value ?? string.Empty).Trim();
			if (text.Length == 0)
				return null;
			// No group separators: "1.5" in a comma-decimal culture must not read as 15.
			const NumberStyles styles = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite | NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
			if (decimal.TryParse(text, styles, CultureInfo.CurrentCulture, out var local))
				return local;
			if (decimal.TryParse(text, styles, CultureInfo.InvariantCulture, out var invariant))
				return invariant;
			return null;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Correct(int id, int chargeId, bool voidCharge, string hoursDelta, int reason, string returnTo, string member, int page,
			CancellationToken cancellationToken)
		{
			if (!_access.CanView)
				return NotFound();
			IActionResult Back() => string.Equals(returnTo, nameof(Charges), StringComparison.Ordinal)
				? RedirectToAction(nameof(Charges), new { id, member = string.IsNullOrWhiteSpace(member) ? null : member, page = page > 1 ? page : (int?)null })
				: BackToList(id);
			if (!_access.CanManage)
			{
				Flash(error: ErrorText(_access.ManageRefusal == HiringErrors.None ? HiringErrors.NotAllowed : _access.ManageRefusal));
				return Back();
			}

			var delta = 0m;
			if (!voidCharge)
			{
				var parsed = ParseHours(hoursDelta);
				if (!parsed.HasValue || parsed.Value == 0m)
				{
					Flash(error: L("HoursDeltaInvalid"));
					return Back();
				}
				delta = parsed.Value;
			}
			var outcome = await _lists.CorrectChargeAsync(DepartmentId, chargeId, voidCharge, delta, reason, Actor, cancellationToken);
			if (outcome.Succeeded)
				Flash(voidCharge ? L("ChargeVoided") : L("ChargeAdjusted"));
			else
				Flash(error: ErrorText(outcome));
			return Back();
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> VerifyChain(int? id, CancellationToken cancellationToken)
		{
			if (!_access.CanView)
				return NotFound();
			var outcome = await _lists.VerifyChainAsync(DepartmentId, UserId, cancellationToken);
			if (!outcome.Succeeded)
				Flash(error: ErrorText(outcome));
			else if (outcome.Value.IsBroken)
				Flash(error: L("ChainBrokenAt", outcome.Value.BrokenAtSequence ?? outcome.Value.Sequence));
			else
				Flash(L("ChainIntact", outcome.Value.RowsChecked));
			return id > 0 ? RedirectToAction(nameof(Details), new { id }) : RedirectToAction(nameof(Index));
		}

		// ---------------------------------------------------------------- the ledger

		[HttpGet]
		public async Task<IActionResult> Charges(int id, string member, int page = 1, CancellationToken cancellationToken = default)
		{
			if (!_access.CanView)
				return NotFound();
			var detail = await _lists.GetListAsync(DepartmentId, id, UserId, cancellationToken);
			if (!detail.Succeeded || detail.Value?.List == null)
				return NotFound();
			page = Math.Max(1, page);
			member = string.IsNullOrWhiteSpace(member) ? null : member.Trim();

			await DepartmentAsync();
			await NamesAsync();
			var outcome = await _lists.GetChargesAsync(DepartmentId, id, UserId, member, (page - 1) * ChargesPageSize, ChargesPageSize + 1);
			if (!outcome.Succeeded)
			{
				Flash(error: ErrorText(outcome));
				return BackToList(id);
			}
			var rows = (outcome.Value ?? new List<CallbackChargeView>()).Where(v => v?.Charge != null).ToList();
			var model = new CallbackChargesView
			{
				ListId = id,
				ListName = detail.Value.List.Name,
				Member = member,
				Page = page,
				HasPrevious = page > 1,
				HasNext = rows.Count > ChargesPageSize,
				Table = new CallbackChargesTableView
				{
					ListId = id,
					ReturnTo = nameof(Charges),
					Member = member,
					Page = page,
					Rows = rows.Take(ChargesPageSize).Select(v => ChargeRowFor(v, true)).ToList(),
					CorrectionReasons = CorrectionReasonChoices()
				}
			};
			foreach (var line in detail.Value.Ranking.Concat(detail.Value.Others).Where(l => l != null && !string.IsNullOrWhiteSpace(l.UserId))
				         .GroupBy(l => l.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
				         .OrderBy(l => string.IsNullOrWhiteSpace(l.Name) ? NameFor(l.UserId) : l.Name, StringComparer.CurrentCultureIgnoreCase))
				model.Members.Add(new CallbackChoice(line.UserId, string.IsNullOrWhiteSpace(line.Name) ? NameFor(line.UserId) : line.Name, Same(line.UserId, member)));
			return View(model);
		}

		// ---------------------------------------------------------------- replay

		[HttpGet]
		public async Task<IActionResult> Replay(int vacancyId, int? snapshotId, CancellationToken cancellationToken)
		{
			if (!_access.CanView)
				return NotFound();
			var snapshots = await _lists.GetSnapshotsForVacancyAsync(DepartmentId, vacancyId, UserId);
			if (!snapshots.Succeeded)
			{
				Flash(error: ErrorText(snapshots));
				return RedirectToAction(nameof(Index));
			}

			var department = await DepartmentAsync();
			await NamesAsync();
			var model = new CallbackReplayView { VacancyId = vacancyId, VacancyLabel = L("VacancyNumber", vacancyId) };
			var vacancy = await _vacancies.GetVacancyAsync(DepartmentId, vacancyId, UserId);
			if (vacancy?.Vacancy != null)
			{
				var shifts = await ShiftNamesAsync();
				var v = vacancy.Vacancy;
				var shift = v.ShiftId.HasValue && shifts.TryGetValue(v.ShiftId.Value, out var shiftName) ? shiftName : CallbacksLookup("NoShift", string.Empty);
				model.VacancyLabel = shift + " · " + FormatInstant(v.StartsOnUtc) + " – " + FormatInstant(v.EndsOnUtc);
			}

			var listNames = new Dictionary<int, string>();
			var lists = await _lists.GetListsAsync(DepartmentId, UserId, true);
			if (lists.Succeeded)
				foreach (var summary in (lists.Value ?? new List<CallbackListSummary>()).Where(s => s?.List != null))
					listNames[summary.List.CallbackListId] = summary.List.Name;

			var rows = (snapshots.Value ?? new List<CallbackListSnapshot>()).Where(s => s != null).OrderByDescending(s => s.TakenOn).ThenByDescending(s => s.CallbackListSnapshotId).ToList();
			var chosen = snapshotId.HasValue ? rows.FirstOrDefault(s => s.CallbackListSnapshotId == snapshotId.Value) : rows.FirstOrDefault();
			if (snapshotId.HasValue && chosen == null)
				return NotFound();
			foreach (var s in rows)
				model.Snapshots.Add(new CallbackSnapshotRow
				{
					Id = s.CallbackListSnapshotId,
					Purpose = EnumText<CallbackSnapshotPurposes>("Purpose", s.Purpose),
					ListName = listNames.TryGetValue(s.CallbackListId, out var name) ? name : L("ListNumber", s.CallbackListId),
					ListVersion = s.ListVersion,
					TakenOn = FormatInstant(s.TakenOn),
					TakenBy = string.IsNullOrWhiteSpace(s.TakenByUserId) ? L("SystemActor") : NameFor(s.TakenByUserId),
					Selected = chosen != null && s.CallbackListSnapshotId == chosen.CallbackListSnapshotId
				});
			if (chosen == null)
				return View(model);

			var outcome = await _lists.ReplayAsync(DepartmentId, chosen.CallbackListSnapshotId, UserId, cancellationToken);
			if (!outcome.Succeeded || outcome.Value?.Result == null)
			{
				// This page renders now (no redirect), so the error goes on its own shell, not into TempData.
				ShowError(ErrorText(outcome));
				return View(model);
			}
			var replay = outcome.Value;
			var result = replay.Result;
			var mismatched = new HashSet<string>(result.Mismatched ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
			var gaps = new HashSet<string>((replay.Gaps ?? new List<CallbackFairnessGap>()).Select(g => g.UserId), StringComparer.OrdinalIgnoreCase);
			model.HasReplay = true;
			model.SnapshotId = chosen.CallbackListSnapshotId;
			model.SnapshotHash = replay.Snapshot?.Hash ?? chosen.Hash ?? string.Empty;
			model.ChargeSequence = replay.Snapshot?.ChargeSequence ?? chosen.ChargeSequence;
			model.HashMatches = result.HashMatches;
			model.OrderMatches = result.OrderMatches;
			model.LedgerMatches = result.LedgerMatches;
			model.IsIntact = result.IsIntact;
			model.FilledBy = string.IsNullOrWhiteSpace(replay.FilledByUserId) ? string.Empty : NameFor(replay.FilledByUserId);
			if (result.Policy != null)
				model.PolicyUsed = EnumText<CallbackListStyles>("Style", result.Policy.Style) + " · " + EnumText<CallbackSeedSources>("Seed", result.Policy.SeedSource) +
				                   (result.Policy.RankFirst ? " · " + L("Field.RankFirst") : string.Empty);
			foreach (var line in replay.Lines.OrderBy(l => l.Position))
			{
				var row = LineRowFor(line);
				row.Mismatched = mismatched.Contains(line.UserId);
				row.FilledSeat = !string.IsNullOrWhiteSpace(replay.FilledByUserId) && Same(line.UserId, replay.FilledByUserId);
				row.Gap = gaps.Contains(line.UserId);
				model.Lines.Add(row);
			}
			model.Mismatched = model.Lines.Where(l => l.Mismatched).Select(l => l.Name).ToList();
			foreach (var gap in (replay.Gaps ?? new List<CallbackFairnessGap>()).OrderBy(g => g.Position))
				model.Gaps.Add(new CallbackLineRow { Position = gap.Position, UserId = gap.UserId, Name = NameFor(gap.UserId), Gap = true });
			model.Charges = new CallbackChargesTableView
			{
				ListId = chosen.CallbackListId,
				ReturnTo = nameof(Details),
				ShowVacancy = false,
				Rows = (replay.Charges ?? new List<CallbackChargeView>()).Where(c => c?.Charge != null).OrderBy(c => c.Charge.Sequence).Select(c => ChargeRowFor(c, false)).ToList()
			};
			return View(model);
		}

		// ---------------------------------------------------------------- metrics

		[HttpGet]
		public async Task<IActionResult> Metrics(int days = 30, int? listId = null, CancellationToken cancellationToken = default)
		{
			// The metrics service has no actor check: the list permission is required here first.
			if (!_access.CanView)
				return NotFound();
			days = days == 90 || days == 365 ? days : 30;
			await DepartmentAsync();
			var now = DateTime.UtcNow;

			// Archived lists too: an archived list's Metrics link names it, and a list that cannot be resolved is refused rather than widened to
			// the whole department. The equalization table shows the active lists and the chosen one.
			var lists = await _lists.GetListsAsync(DepartmentId, UserId, true);
			var summaries = lists.Succeeded ? (lists.Value ?? new List<CallbackListSummary>()).Where(s => s?.List != null).ToList() : new List<CallbackListSummary>();
			if (listId.HasValue && summaries.All(s => s.List.CallbackListId != listId.Value))
				return NotFound();
			summaries = summaries.Where(s => s.List.IsActive || s.List.CallbackListId == listId).ToList();

			var fill = await _metrics.GetFillMetricsAsync(DepartmentId, now.AddDays(-days), now, listId, cancellationToken) ?? new HiringFillMetrics();
			var model = new CallbackMetricsView
			{
				Days = days,
				ListId = listId,
				Vacancies = fill.Vacancies,
				Filled = fill.Filled,
				FilledVoluntary = fill.FilledVoluntary,
				FilledByPosting = fill.FilledByPosting,
				ForcedHires = fill.ForcedHires,
				Unfilled = fill.Unfilled,
				FillRate = fill.FillRate.HasValue ? fill.FillRate.Value.ToString("P0", CultureInfo.CurrentCulture) : L("NotApplicable"),
				MedianHoursToFill = fill.MedianHoursToFill.HasValue ? L("HoursValue", fill.MedianHoursToFill.Value.ToString("0.#", CultureInfo.CurrentCulture)) : L("NotApplicable"),
				OffersPerFill = fill.OffersPerFill.HasValue ? fill.OffersPerFill.Value.ToString("0.#", CultureInfo.CurrentCulture) : L("NotApplicable"),
				MedianResponse = fill.MedianResponseMinutes.HasValue ? L("MinutesValue", fill.MedianResponseMinutes.Value.ToString("0", CultureInfo.CurrentCulture)) : L("NotApplicable"),
				Offers = fill.Offers,
				Accepted = fill.Accepted,
				Declined = fill.Declined,
				NoAnswer = fill.NoAnswer,
				ContactErrors = fill.ContactErrors,
				Skipped = fill.Skipped,
				Bypassed = fill.Bypassed
			};
			// The service orders ranks (rank order, lower first; no rank last).
			foreach (var rank in fill.ByRank ?? new List<HiringRankHours>())
				model.ByRank.Add(new CallbackRankHoursRow
				{
					Rank = string.IsNullOrWhiteSpace(rank.RankName) ? L("NoRank") : rank.RankName,
					SortWeight = rank.SortWeight,
					Members = rank.Members,
					HoursOffered = FormatHours(rank.HoursOffered),
					HoursCharged = FormatHours(rank.HoursCharged)
				});

			foreach (var summary in summaries)
			{
				model.Lists.Add(new CallbackChoice(summary.List.CallbackListId.ToString(CultureInfo.InvariantCulture),
					summary.List.IsActive ? summary.List.Name : L("ArchivedListName", summary.List.Name), listId == summary.List.CallbackListId));
				var equalization = await _metrics.GetEqualizationAsync(DepartmentId, summary.List.CallbackListId, now, cancellationToken);
				if (equalization == null)
					continue;
				var selected = listId == summary.List.CallbackListId;
				model.Equalization.Add(new CallbackEqualizationRow
				{
					ListId = summary.List.CallbackListId,
					ListName = summary.List.Name,
					Members = equalization.Members?.Count ?? 0,
					Average = FormatHours(equalization.Average),
					Spread = FormatHours(equalization.Spread),
					StandardDeviation = FormatHours(equalization.StandardDeviation),
					PeriodStarted = FormatInstant(equalization.PeriodStartedOn),
					Selected = selected
				});
				if (selected)
				{
					model.SelectedListName = summary.List.Name;
					await NamesAsync();
					// Ranked order (the service numbers members by the list's policy); exempt members, with no position, last.
					model.SelectedMembers = (equalization.Members ?? new List<CallbackListLine>()).Where(m => m != null).OrderBy(m => m.Position > 0 ? 0 : 1)
						.ThenBy(m => m.Position).Select(LineRowFor).ToList();
				}
			}
			return View(model);
		}

		/// <summary>The member's own rows with their correction flags, read from the correction rows among them (a correction names the member).</summary>
		public static List<CallbackChargeView> OwnChargeViews(IEnumerable<CallbackListCharge> charges)
		{
			var rows = (charges ?? Enumerable.Empty<CallbackListCharge>()).Where(c => c != null).ToList();
			var corrections = rows.Where(r => r.Kind == (int)CallbackChargeKinds.Correction && r.CorrectsChargeId.HasValue).ToList();
			var corrected = new HashSet<int>(corrections.Select(r => r.CorrectsChargeId.Value));
			var voided = new HashSet<int>(corrections.Where(r => (r.Flags & (int)CallbackChargeFlags.Void) != 0).Select(r => r.CorrectsChargeId.Value));
			return rows.Select(r => new CallbackChargeView
			{
				Charge = r,
				IsCorrected = corrected.Contains(r.CallbackListChargeId),
				IsVoided = voided.Contains(r.CallbackListChargeId)
			}).ToList();
		}

		// ---------------------------------------------------------------- my lists (the member's picklist)

		[HttpGet]
		public async Task<IActionResult> MyLists(CancellationToken cancellationToken)
		{
			await DepartmentAsync();
			await NamesAsync();
			var shifts = await ShiftNamesAsync();
			var model = new MyListsView();
			foreach (var position in await _lists.GetMyListsAsync(DepartmentId, UserId, cancellationToken) ?? new List<MyCallbackPosition>())
			{
				if (position == null)
					continue;
				var row = new MyListRow
				{
					ListId = position.CallbackListId,
					ListName = position.ListName,
					StyleName = EnumText<CallbackListStyles>("Style", position.Style),
					FillKinds = FillKindsText(position.FillKinds),
					Position = position.Position > 0 ? L("PositionOf", position.Position, position.RankedMembers)
						: position.IsExempt ? L("ExemptNow") : L("NotRankedNow"),
					Tier = position.Tier,
					ShowTier = position.Tier > 1,
					Hours = FormatHours(position.Hours),
					IsExempt = position.IsExempt,
					PeriodStarted = FormatInstant(position.PeriodStartedOn)
				};
				// The member's own correction rows mark the rows they correct (the void badge and strike-through), as the manager ledger does.
				foreach (var view in OwnChargeViews(position.Charges))
					row.Charges.Add(ChargeRowFor(view, false));
				model.Lists.Add(row);
			}

			foreach (var item in await _lists.GetMyOfferHistoryAsync(DepartmentId, UserId, HistoryRows) ?? new List<MyOfferHistoryItem>())
			{
				if (item?.Charge == null)
					continue;
				var vacancy = item.Vacancy;
				model.History.Add(new MyOfferHistoryRow
				{
					When = vacancy == null ? string.Empty : FormatInstant(vacancy.StartsOnUtc) + " – " + FormatInstant(vacancy.EndsOnUtc),
					ShiftName = vacancy?.ShiftId != null && shifts.TryGetValue(vacancy.ShiftId.Value, out var shiftName) ? shiftName : string.Empty,
					ListName = item.ListName ?? string.Empty,
					ListRank = item.Offer?.ListRank != null ? item.Offer.ListRank.Value.ToString(CultureInfo.CurrentCulture) : string.Empty,
					OfferStatus = item.Offer == null ? string.Empty
						: Enum.IsDefined(typeof(VacancyOfferStatuses), item.Offer.Status)
							? CallbacksLookup("OfferStatus." + (VacancyOfferStatuses)item.Offer.Status, ((VacancyOfferStatuses)item.Offer.Status).ToString())
							: string.Empty,
					Outcome = EnumText<CallbackChargeKinds>("ChargeKind", item.Charge.Kind),
					Hours = item.Charge.Hours == 0m ? string.Empty : FormatHours(item.Charge.Hours),
					Recorded = FormatInstant(item.Charge.OccurredUtc)
				});
			}
			return View(model);
		}
	}
}

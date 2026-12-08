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
using Resgrid.Model.LaborRules;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Models.LaborRules;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Labor Rules (Shifts SM4, shifts plan §4.12, R11, R12, R26; free tier D4): rule sets added from the safety packs (NWCG, EU WTD,
	/// UK WTR, Canada federal, fatigue basics) or custom, each rule's limits, severity and check points, activation after a 28-day impact
	/// preview, retirement, working time opt-outs and the overrides log of the last 90 days. Manage Labor Rules (148) holders and department
	/// admins see every page; Override Labor Rules (149) holders see the overrides log. Every page 404s while the Shifts.LaborRules flag or
	/// the Shifts module is off. <see cref="ILaborRulesService"/> enforces every rule; this controller shapes pages.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class LaborRulesController : SecureBaseController
	{
		public const string ShellKey = "LaborRulesShell";
		public const string MessageKey = "LaborRulesMessage";
		public const string ErrorKey = "LaborRulesError";

		/// <summary>The overrides log covers this many days.</summary>
		public const int OverridesLogDays = 90;

		private readonly ILaborRulesService _labor;
		private readonly IDepartmentsService _departments;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.LaborRules.LaborRules> _text;

		private LaborRuleAccess _access;
		private Dictionary<string, string> _names;
		private LaborRuleClock _clock;

		public LaborRulesController(ILaborRulesService labor, IDepartmentsService departments,
			IStringLocalizer<Resgrid.Localization.Areas.User.LaborRules.LaborRules> text)
		{
			_labor = labor;
			_departments = departments;
			_text = text;
		}

		// ---------------------------------------------------------------- request plumbing

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			if (!SettingsHelper.IsShiftsEnabled() || !await _labor.IsEnabledAsync(DepartmentId))
			{
				context.Result = NotFound();
				return;
			}

			_access = await _labor.GetAccessAsync(DepartmentId, UserId);
			if (_access == null || !_access.IsMember || !_access.CanViewOverrides)
			{
				context.Result = NotFound();
				return;
			}

			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShellKey] = new LaborRulesShellView
			{
				CanManage = _access.CanManage,
				CanViewOverrides = _access.CanViewOverrides,
				Message = isGet ? TempData?[MessageKey] as string : null,
				Error = isGet ? TempData?[ErrorKey] as string : null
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

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null)
				return;
			if (!string.IsNullOrWhiteSpace(message))
				TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error))
				TempData[ErrorKey] = error;
		}

		/// <summary>A refusal as the member reads it ("Error.{name}", the parameter's own reason for invalid limits).</summary>
		internal string ErrorText(LaborRuleErrors error, LaborRuleParameterErrors parameterError = LaborRuleParameterErrors.None)
		{
			if (error == LaborRuleErrors.InvalidParameters && parameterError != LaborRuleParameterErrors.None)
				return Lookup("ParamError." + parameterError, L("Error.InvalidParameters"));
			return Lookup("Error." + error, L("Error.NotAllowed"));
		}

		private string ErrorText<T>(LaborRuleOutcome<T> outcome) => ErrorText(outcome.Error, outcome.ParameterError);

		private async Task<Dictionary<string, string>> NamesAsync()
		{
			if (_names != null)
				return _names;
			_names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var name in await _departments.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
			{
				if (name != null && !string.IsNullOrWhiteSpace(name.UserId))
					_names.TryAdd(name.UserId, name.Name);
			}
			return _names;
		}

		private string Name(string userId) => userId != null && _names != null && _names.TryGetValue(userId, out var name) ? name : userId;

		private async Task<LaborRuleClock> ClockAsync()
		{
			if (_clock != null)
				return _clock;
			_clock = LaborRuleClock.For(await _departments.GetDepartmentByIdAsync(DepartmentId, false));
			return _clock;
		}

		private async Task<DateTime> TodayAsync() => (await ClockAsync()).LocalDate(DateTime.UtcNow);

		internal static DateTime? ParseDate(string text) =>
			DateTime.TryParseExact((text ?? string.Empty).Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : (DateTime?)null;

		private string PackName(string key) => string.IsNullOrWhiteSpace(key) ? L("Pack.Custom.Name") : Lookup("Pack." + key + ".Name", key);

		private string ClassesText(string csv)
		{
			var classes = LaborRulesService.ParseClasses(csv);
			if (classes.Count == 0)
				return L("AllMembers");
			return string.Join(", ", classes.OrderBy(c => c).Select(c =>
				Enum.IsDefined(typeof(MemberLaborClassKinds), c) ? L("Class." + (MemberLaborClassKinds)c) : c.ToString(CultureInfo.InvariantCulture)));
		}

		private IActionResult NotManager() => NotFound();

		// ---------------------------------------------------------------- rule sets

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			if (!_access.CanManage)
				return RedirectToAction(nameof(Overrides));

			var model = new LaborRuleSetsIndexView { Today = await TodayAsync() };
			foreach (var view in (await _labor.GetRuleSetsAsync(DepartmentId)).OrderByDescending(v => v.Set.IsActive).ThenBy(v => v.Set.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				model.Sets.Add(new LaborRuleSetRow
				{
					Set = view.Set,
					RuleCount = view.Rules.Count,
					PackName = PackName(view.Set.PackKey),
					AppliesTo = ClassesText(view.Set.AppliesToClasses)
				});
			}
			foreach (var pack in _labor.GetPacks())
			{
				model.Packs.Add(new LaborRulePackOption
				{
					Key = pack.Key,
					Name = PackName(pack.Key),
					Description = Lookup("Pack." + pack.Key + ".Description", string.Empty),
					RuleCount = pack.Rules.Count
				});
			}
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> AddPack(string packKey, string name, string effectiveFrom, CancellationToken cancellationToken = default)
		{
			if (!_access.CanManage)
				return NotManager();
			// Today only when no date was given; a date that cannot be read is refused, not replaced.
			var date = string.IsNullOrWhiteSpace(effectiveFrom) ? await TodayAsync() : ParseDate(effectiveFrom);
			if (!date.HasValue)
			{
				Flash(error: ErrorText(LaborRuleErrors.InvalidEffectiveDate));
				return RedirectToAction(nameof(Index));
			}
			var cleanName = string.IsNullOrWhiteSpace(name) ? PackName(packKey) : name;
			var outcome = await _labor.AddPackAsync(DepartmentId, packKey, cleanName, date.Value, UserId, cancellationToken);
			if (!outcome.Success)
			{
				Flash(error: ErrorText(outcome));
				return RedirectToAction(nameof(Index));
			}
			Flash(L("Added"));
			return RedirectToAction(nameof(Set), new { id = outcome.Value.LaborRuleSetId });
		}

		[HttpGet]
		public async Task<IActionResult> Set(int id, int? addKind)
		{
			if (!_access.CanManage)
				return NotManager();
			var view = await _labor.GetRuleSetAsync(DepartmentId, id);
			if (view == null)
				return NotFound();

			var model = new LaborRuleSetEditView
			{
				Set = view.Set,
				Classes = LaborRulesService.ParseClasses(view.Set.AppliesToClasses),
				PackName = PackName(view.Set.PackKey)
			};
			foreach (var rule in view.Rules)
			{
				if (!LaborRuleParameters.IsKnownKind(rule.Kind))
					continue;
				var kind = (LaborRuleKinds)rule.Kind;
				LaborRuleParameters.TryParse(kind, rule.Parameters, out var parameters);
				model.Rules.Add(new LaborRuleRowView
				{
					Rule = rule,
					Kind = kind,
					Parameters = (parameters ?? new LaborRuleParameters()).WithDefaults(kind),
					Fields = LaborRuleParameters.FieldsFor(kind),
					Prefix = "rule-" + rule.LaborRuleId.ToString(CultureInfo.InvariantCulture)
				});
			}
			if (addKind.HasValue && LaborRuleParameters.IsKnownKind(addKind.Value))
			{
				var kind = (LaborRuleKinds)addKind.Value;
				model.NewRule = new LaborRuleRowView
				{
					Rule = new LaborRule
					{
						DepartmentId = DepartmentId,
						LaborRuleSetId = view.Set.LaborRuleSetId,
						Kind = addKind.Value,
						Severity = (int)(kind == LaborRuleKinds.BreakAfterHours ? LaborRuleSeverities.Info : LaborRuleSeverities.Warn),
						AppliesAt = (int)LaborRulePacks.Scheduling,
						IsActive = true
					},
					Kind = kind,
					Parameters = LaborRuleParameters.Defaults(kind),
					Fields = LaborRuleParameters.FieldsFor(kind),
					Prefix = "rule-new"
				};
			}
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveSet(LaborRuleSetForm form, CancellationToken cancellationToken = default)
		{
			if (!_access.CanManage)
				return NotManager();
			form ??= new LaborRuleSetForm();
			var existing = await _labor.GetRuleSetAsync(DepartmentId, form.LaborRuleSetId);
			if (existing == null)
				return NotFound();
			var date = ParseDate(form.EffectiveFrom);
			if (!date.HasValue)
			{
				Flash(error: ErrorText(LaborRuleErrors.InvalidEffectiveDate));
				return RedirectToAction(nameof(Set), new { id = form.LaborRuleSetId });
			}
			// Details only: activation and deactivation are their own actions (a stale active switch never reactivates the set).
			var outcome = await _labor.SaveRuleSetDetailsAsync(new LaborRuleSet
			{
				LaborRuleSetId = existing.Set.LaborRuleSetId,
				DepartmentId = DepartmentId,
				Name = form.Name,
				EffectiveFrom = date.Value,
				AppliesToClasses = string.Join(",", (form.Classes ?? new List<int>()).Distinct().Select(c => c.ToString(CultureInfo.InvariantCulture)))
			}, UserId, cancellationToken);
			if (outcome.Success)
				Flash(L("Saved"));
			else
				Flash(error: ErrorText(outcome));
			return RedirectToAction(nameof(Set), new { id = form.LaborRuleSetId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveRule(LaborRuleForm form, CancellationToken cancellationToken = default)
		{
			if (!_access.CanManage)
				return NotManager();
			form ??= new LaborRuleForm();
			var parameters = form.ToParameters();
			if (parameters == null || !LaborRuleParameters.IsKnownKind(form.Kind))
			{
				Flash(error: parameters == null ? ErrorText(LaborRuleErrors.InvalidParameters, LaborRuleParameterErrors.Unreadable) : ErrorText(LaborRuleErrors.InvalidKind));
				return RedirectToAction(nameof(Set), new { id = form.LaborRuleSetId });
			}
			var kind = (LaborRuleKinds)form.Kind;
			var points = (form.Points ?? new List<int>()).Aggregate(0, (all, p) => all | p);
			var outcome = await _labor.SaveRuleAsync(new LaborRule
			{
				LaborRuleId = form.LaborRuleId,
				LaborRuleSetId = form.LaborRuleSetId,
				DepartmentId = DepartmentId,
				Kind = form.Kind,
				Parameters = parameters.Serialize(kind),
				Severity = form.Severity,
				AppliesAt = points,
				IsActive = form.IsActive
			}, UserId, cancellationToken);
			if (outcome.Success)
				Flash(L("Saved"));
			else
				Flash(error: ErrorText(outcome));
			return RedirectToAction(nameof(Set), new { id = form.LaborRuleSetId });
		}

		[HttpGet]
		public async Task<IActionResult> Preview(int id, CancellationToken cancellationToken = default)
		{
			if (!_access.CanManage)
				return NotManager();
			var view = await _labor.GetRuleSetAsync(DepartmentId, id);
			if (view == null)
				return NotFound();
			var outcome = await _labor.PreviewActivationAsync(DepartmentId, id, UserId, cancellationToken);
			if (!outcome.Success)
			{
				Flash(error: ErrorText(outcome));
				return RedirectToAction(nameof(Index));
			}

			await NamesAsync();
			var clock = await ClockAsync();
			var model = new LaborRulePreviewView { Set = view.Set, Preview = outcome.Value };
			foreach (var member in outcome.Value.Members)
			{
				model.Members.Add(new LaborRuleMemberFindings
				{
					MemberName = Name(member.UserId),
					Lines = LaborRuleFormat.Lines(member.Findings.Select(f => ((string)null, f)), null, clock)
				});
			}
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Activate(int id, CancellationToken cancellationToken = default)
		{
			if (!_access.CanManage)
				return NotManager();
			var outcome = await _labor.ActivateRuleSetAsync(DepartmentId, id, UserId, cancellationToken);
			if (!outcome.Success)
			{
				Flash(error: ErrorText(outcome));
				return RedirectToAction(nameof(Preview), new { id });
			}
			Flash(L("Activated"));
			return RedirectToAction(nameof(Index));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Deactivate(int id, CancellationToken cancellationToken = default)
		{
			if (!_access.CanManage)
				return NotManager();
			var view = await _labor.GetRuleSetAsync(DepartmentId, id);
			if (view == null)
				return NotFound();
			var set = view.Set;
			var outcome = await _labor.SaveRuleSetAsync(new LaborRuleSet
			{
				LaborRuleSetId = set.LaborRuleSetId,
				DepartmentId = DepartmentId,
				Name = set.Name,
				EffectiveFrom = set.EffectiveFrom,
				AppliesToClasses = set.AppliesToClasses,
				IsActive = false
			}, UserId, cancellationToken);
			if (outcome.Success)
				Flash(L("Deactivated"));
			else
				Flash(error: ErrorText(outcome));
			return RedirectToAction(nameof(Index));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Retire(int id, CancellationToken cancellationToken = default)
		{
			if (!_access.CanManage)
				return NotManager();
			var outcome = await _labor.DeleteRuleSetAsync(DepartmentId, id, UserId, cancellationToken);
			if (outcome.Success)
				Flash(L("Retired"));
			else
				Flash(error: ErrorText(outcome));
			return RedirectToAction(nameof(Index));
		}

		// ---------------------------------------------------------------- opt-outs

		[HttpGet]
		public async Task<IActionResult> OptOuts()
		{
			if (!_access.CanManage)
				return NotManager();
			var names = await NamesAsync();
			var today = await TodayAsync();
			var model = new LaborRuleOptOutsView { Today = today };
			foreach (var row in (await _labor.GetOptOutsAsync(DepartmentId)).OrderBy(o => o.WithdrawnOn.HasValue).ThenByDescending(o => o.SignedOn))
			{
				model.Rows.Add(new LaborRuleOptOutRow
				{
					OptOut = row,
					MemberName = Name(row.UserId),
					RecordedByName = Name(row.RecordedByUserId),
					InForce = row.SignedOn.Date <= today && (row.WithdrawnOn == null || row.WithdrawnOn.Value.Date > today)
				});
			}
			foreach (var member in (await _departments.GetAllMembersForDepartmentAsync(DepartmentId) ?? new List<DepartmentMember>())
				         .Where(m => DepartmentMemberStateHelper.IsCurrentMember(m, DepartmentId)))
			{
				if (!model.Members.Any(m => string.Equals(m.Key, member.UserId, StringComparison.OrdinalIgnoreCase)))
					model.Members.Add(new KeyValuePair<string, string>(member.UserId, Name(member.UserId)));
			}
			model.Members = model.Members.OrderBy(m => m.Value, StringComparer.CurrentCultureIgnoreCase).ToList();
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> RecordOptOut(string userId, string signedOn, CancellationToken cancellationToken = default)
		{
			if (!_access.CanManage)
				return NotManager();
			var date = ParseDate(signedOn);
			if (!date.HasValue)
			{
				Flash(error: ErrorText(LaborRuleErrors.InvalidDate));
				return RedirectToAction(nameof(OptOuts));
			}
			var outcome = await _labor.RecordOptOutAsync(DepartmentId, userId, (int)LaborRuleKinds.RollingAverageHours, date.Value, UserId, cancellationToken);
			if (outcome.Success)
				Flash(L("OptOutRecorded"));
			else
				Flash(error: ErrorText(outcome));
			return RedirectToAction(nameof(OptOuts));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> WithdrawOptOut(int id, string withdrawnOn, CancellationToken cancellationToken = default)
		{
			if (!_access.CanManage)
				return NotManager();
			// Today only when no date was given; a date that cannot be read withdraws nothing.
			var date = string.IsNullOrWhiteSpace(withdrawnOn) ? await TodayAsync() : ParseDate(withdrawnOn);
			if (!date.HasValue)
			{
				Flash(error: ErrorText(LaborRuleErrors.InvalidDate));
				return RedirectToAction(nameof(OptOuts));
			}
			var outcome = await _labor.WithdrawOptOutAsync(DepartmentId, id, date.Value, UserId, cancellationToken);
			if (outcome.Success)
				Flash(L("OptOutWithdrawn"));
			else
				Flash(error: ErrorText(outcome));
			return RedirectToAction(nameof(OptOuts));
		}

		// ---------------------------------------------------------------- overrides

		[HttpGet]
		public async Task<IActionResult> Overrides()
		{
			var model = await OverridesModelAsync();
			return View("Overrides", model);
		}

		/// <summary>
		/// ADP catalog 43 reveal: the reveal module posts the grant here after step-up (in the hidden field the grant context reads) and the log
		/// renders with the override reasons the viewer may read. Without a valid grant the page renders as Overrides does (withheld).
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> OverridesRevealed()
		{
			var model = await OverridesModelAsync();
			Response.Headers["Cache-Control"] = "no-store";
			if (!model.AnyWithheld && model.Rows.Any(r => r.View.Reason != null))
			{
				model.Revealed = true;
				model.GrantExpiresOnUtc = HttpProtectedGrantContext.ReadExpiry(Request);
			}
			return View("Overrides", model);
		}

		private async Task<LaborRuleOverridesView> OverridesModelAsync()
		{
			await NamesAsync();
			var clock = await ClockAsync();
			var model = new LaborRuleOverridesView { Days = OverridesLogDays };
			foreach (var view in (await _labor.GetOverridesAsync(DepartmentId, UserId, OverridesLogDays)).OrderByDescending(v => v.Override.OverriddenOn))
			{
				var o = view.Override;
				model.Rows.Add(new LaborRuleOverrideRow
				{
					View = view,
					When = clock.ToLocal(o.OverriddenOn).ToString("g", CultureInfo.CurrentCulture),
					MemberName = Name(o.SubjectUserId),
					ByName = Name(o.OverriddenByUserId),
					KindName = LaborRuleFormat.KindName(o.Kind),
					SeverityName = LaborRuleFormat.SeverityName(o.Severity),
					PointName = LaborRuleFormat.Points(o.Point),
					Subject = string.Equals(o.SubjectKind, LaborRulesService.SubjectTrade, StringComparison.OrdinalIgnoreCase)
						? L("Point.Trade") + " " + o.SubjectId
						: L("SubjectShiftDay") + " " + o.SubjectId
				});
				if (view.ReasonWithheld)
					model.AnyWithheld = true;
			}
			return model;
		}
	}
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Localization.Areas.User.LaborRules;
using Resgrid.Model;
using Resgrid.Model.LaborRules;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Services;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;
using Resgrid.Web.Services.Models.v4.LaborRules;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM4 labor rules for the apps (free tier D4, shifts plan §4.12): the caller's access, the safety packs, the department's rule sets
	/// with their rules, adding from a pack, saving a set or a rule (every change raises the set's version), retiring a set, the 28-day
	/// activation preview and activation, working time opt-outs, the overrides log, and a member's check against a shift day. Every action is
	/// 404 while the department's Shifts.LaborRules flag or the Shifts module is off; <see cref="ILaborRulesService"/> decides every right
	/// (Manage Labor Rules 148, Override Labor Rules 149).
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class LaborRulesController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private const string DateFormat = "yyyy-MM-dd";

		/// <summary>The overrides log reaches back this far by default.</summary>
		public const int DefaultOverrideDays = 90;

		private readonly ILaborRulesService _labor;
		private readonly IDepartmentsService _departmentsService;

		/// <summary>Shifts labor rules for the apps.</summary>
		public LaborRulesController(ILaborRulesService labor, IDepartmentsService departmentsService)
		{
			_labor = labor;
			_departmentsService = departmentsService;
		}
		#endregion Members and Constructors

		#region Access, packs and rule sets

		/// <summary>What the caller may do with labor rules.</summary>
		[HttpGet("GetLaborRulesAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetLaborRulesAccessResult>> GetLaborRulesAccess()
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var access = await _labor.GetAccessAsync(DepartmentId, UserId);
			return Reply(new GetLaborRulesAccessResult
			{
				Data = new LaborRulesAccessResultData
				{
					Enabled = access.Enabled,
					CanManage = access.IsMember && access.CanManage,
					CanOverride = access.IsMember && access.CanOverride,
					OverrideLockedToGroup = access.OverrideLockedToGroup,
					CanViewOverrides = access.IsMember && access.CanViewOverrides
				}
			});
		}

		/// <summary>The department's rule sets with their rules (Manage Labor Rules).</summary>
		[HttpGet("GetRuleSets")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetLaborRuleSetsResult>> GetRuleSets()
		{
			if (!await IsEnabledAsync() || !(await _labor.GetAccessAsync(DepartmentId, UserId)).CanManage)
				return NotFound();
			var result = new GetLaborRuleSetsResult { Data = (await _labor.GetRuleSetsAsync(DepartmentId)).Select(SetData).ToList() };
			return Reply(result, result.Data.Count);
		}

		/// <summary>The free safety packs (NWCG work/rest, EU WTD, UK WTR, Canada federal, fatigue basics, custom).</summary>
		[HttpGet("GetPacks")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetLaborRulePacksResult>> GetPacks()
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var result = new GetLaborRulePacksResult
			{
				Data = _labor.GetPacks().Select(p => new LaborRulePackData
				{
					Key = p.Key,
					Name = LaborRulesText.Get("Pack." + p.Key + ".Name"),
					Description = LaborRulesText.Get("Pack." + p.Key + ".Description"),
					Source = p.Source,
					Rules = p.Rules.Select((r, i) => new LaborRuleData
					{
						Kind = (int)r.Kind,
						KindName = LaborRulesText.KindName(r.Kind.ToString()),
						Parameters = r.Parameters.Serialize(r.Kind),
						Severity = (int)r.Severity,
						AppliesAt = (int)r.AppliesAt,
						IsActive = true,
						SortOrder = i
					}).ToList()
				}).ToList(),
				LegalNotice = LaborRulesText.Get("LegalNoticeTitle") + " " + LaborRulesText.Get("PackSourceNote")
			};
			return Reply(result, result.Data.Count);
		}

		/// <summary>Adds an inactive rule set from a pack (preview and activate it next).</summary>
		[HttpPost("AddPack")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<LaborRuleActionResult>> AddPack([FromBody] AddLaborRulePackInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			DateTime date;
			if (string.IsNullOrWhiteSpace(input.EffectiveFrom))
				date = await TodayAsync();
			else if (!TryDate(input.EffectiveFrom, out date))
				return ActionReply(LaborRuleErrors.InvalidEffectiveDate);
			var name = string.IsNullOrWhiteSpace(input.Name) ? LaborRulesText.Get("Pack." + input.PackKey + ".Name") : input.Name;
			var outcome = await _labor.AddPackAsync(DepartmentId, input.PackKey, name, date, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.ParameterError, outcome.Value?.LaborRuleSetId);
		}

		/// <summary>Saves a set's name, effective date and labor classes; IsActive true on an inactive set activates it, false deactivates.</summary>
		[HttpPost("SaveRuleSet")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<LaborRuleActionResult>> SaveRuleSet([FromBody] SaveLaborRuleSetInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			if (!TryDate(input.EffectiveFrom, out var date))
				return ActionReply(LaborRuleErrors.InvalidEffectiveDate);
			var outcome = await _labor.SaveRuleSetAsync(new LaborRuleSet
			{
				LaborRuleSetId = input.LaborRuleSetId,
				DepartmentId = DepartmentId,
				Name = input.Name,
				EffectiveFrom = date,
				AppliesToClasses = string.Join(",", (input.AppliesToClasses ?? new List<int>()).Distinct().Select(c => c.ToString(CultureInfo.InvariantCulture))),
				IsActive = input.IsActive
			}, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.ParameterError, outcome.Value?.LaborRuleSetId);
		}

		/// <summary>Creates or updates one rule of a set (the kind is fixed once saved; a break rule only informs or warns).</summary>
		[HttpPost("SaveRule")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<LaborRuleActionResult>> SaveRule([FromBody] SaveLaborRuleInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _labor.SaveRuleAsync(new LaborRule
			{
				LaborRuleId = input.LaborRuleId,
				LaborRuleSetId = input.LaborRuleSetId,
				DepartmentId = DepartmentId,
				Kind = input.Kind,
				Parameters = input.Parameters,
				Severity = input.Severity,
				AppliesAt = input.AppliesAt,
				IsActive = input.IsActive
			}, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.ParameterError, outcome.Value?.LaborRuleId);
		}

		/// <summary>Retires a rule set (it stops checking at once; kept for the overrides that name it).</summary>
		[HttpPost("DeleteRuleSet")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<LaborRuleActionResult>> DeleteRuleSet([FromBody] LaborRuleSetIdInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _labor.DeleteRuleSetAsync(DepartmentId, input.LaborRuleSetId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.ParameterError, outcome.Success ? input.LaborRuleSetId : (int?)null);
		}

		/// <summary>What activating the set would flag on the roster of the next 28 days.</summary>
		[HttpGet("PreviewActivation")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<LaborRuleActionResult>> PreviewActivation(int laborRuleSetId, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var outcome = await _labor.PreviewActivationAsync(DepartmentId, laborRuleSetId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.ParameterError, outcome.Success ? laborRuleSetId : (int?)null, await PreviewDataAsync(outcome.Value));
		}

		/// <summary>Activates the set (audited, raises the labor rule workflow event) and returns its preview.</summary>
		[HttpPost("ActivateRuleSet")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<LaborRuleActionResult>> ActivateRuleSet([FromBody] LaborRuleSetIdInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			var outcome = await _labor.ActivateRuleSetAsync(DepartmentId, input.LaborRuleSetId, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.ParameterError, outcome.Success ? input.LaborRuleSetId : (int?)null, await PreviewDataAsync(outcome.Value));
		}

		#endregion Access, packs and rule sets

		#region Opt-outs and overrides

		/// <summary>Working time opt-outs (Manage Labor Rules), optionally one member's.</summary>
		[HttpGet("GetOptOuts")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetLaborRuleOptOutsResult>> GetOptOuts(string userId = null)
		{
			if (!await IsEnabledAsync() || !(await _labor.GetAccessAsync(DepartmentId, UserId)).CanManage)
				return NotFound();
			var result = new GetLaborRuleOptOutsResult
			{
				Data = (await _labor.GetOptOutsAsync(DepartmentId, string.IsNullOrWhiteSpace(userId) ? null : userId)).Select(o => new LaborRuleOptOutData
				{
					LaborRuleOptOutId = o.LaborRuleOptOutId,
					UserId = o.UserId,
					Kind = o.Kind,
					SignedOn = Date(o.SignedOn),
					WithdrawnOn = o.WithdrawnOn.HasValue ? Date(o.WithdrawnOn.Value) : null,
					RecordedByUserId = o.RecordedByUserId,
					RecordedOn = o.RecordedOn
				}).ToList()
			};
			return Reply(result, result.Data.Count);
		}

		/// <summary>Records a member's signed opt-out of the 48-hour average week.</summary>
		[HttpPost("SaveOptOut")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<LaborRuleActionResult>> SaveOptOut([FromBody] SaveLaborRuleOptOutInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			if (!TryDate(input.SignedOn, out var date))
				return ActionReply(LaborRuleErrors.InvalidDate);
			var kind = input.Kind == 0 ? (int)LaborRuleKinds.RollingAverageHours : input.Kind;
			var outcome = await _labor.RecordOptOutAsync(DepartmentId, input.UserId, kind, date, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.ParameterError, outcome.Value?.LaborRuleOptOutId);
		}

		/// <summary>Withdraws an opt-out from a date (today when empty).</summary>
		[HttpPost("WithdrawOptOut")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<LaborRuleActionResult>> WithdrawOptOut([FromBody] WithdrawLaborRuleOptOutInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");
			DateTime date;
			if (string.IsNullOrWhiteSpace(input.WithdrawnOn))
				date = await TodayAsync();
			else if (!TryDate(input.WithdrawnOn, out date))
				return ActionReply(LaborRuleErrors.InvalidDate);
			var outcome = await _labor.WithdrawOptOutAsync(DepartmentId, input.LaborRuleOptOutId, date, UserId, cancellationToken);
			return ActionReply(outcome.Error, outcome.ParameterError, outcome.Value?.LaborRuleOptOutId);
		}

		/// <summary>
		/// Overrides of the last <paramref name="days"/> days (90 by default) the caller may see: everything for Manage holders and unlocked
		/// Override holders, the caller's groups for an Override holder locked to group, otherwise the caller's own. Reasons are ADP catalog 43:
		/// revealed only with a live grant.
		/// </summary>
		[HttpGet("GetOverrides")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetLaborRuleOverridesResult>> GetOverrides(int days = DefaultOverrideDays)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var result = new GetLaborRuleOverridesResult
			{
				Data = (await _labor.GetOverridesAsync(DepartmentId, UserId, days)).Select(v => new LaborRuleOverrideData
				{
					LaborRuleOverrideId = v.Override.LaborRuleOverrideId,
					LaborRuleSetId = v.Override.LaborRuleSetId,
					SetName = v.SetName,
					RuleSetVersion = v.Override.RuleSetVersion,
					LaborRuleId = v.Override.LaborRuleId,
					Kind = v.Override.Kind,
					Severity = v.Override.Severity,
					Point = v.Override.Point,
					SubjectUserId = v.Override.SubjectUserId,
					SubjectKind = v.Override.SubjectKind,
					SubjectId = v.Override.SubjectId,
					Measure = v.Override.Measure,
					Reason = v.Reason,
					ReasonWithheld = v.ReasonWithheld,
					OverriddenByUserId = v.Override.OverriddenByUserId,
					OverriddenOn = v.Override.OverriddenOn
				}).ToList()
			};
			return Reply(result, result.Data.Count);
		}

		/// <summary>
		/// A member's labor rule check against a shift day (sign-up when it is the caller, assignment otherwise): the findings, whether a reason
		/// is needed, and whether the caller could override a Block. Records nothing. Another member's check needs Manage or Override Labor Rules.
		/// </summary>
		[HttpGet("CheckShiftDay")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CheckLaborRulesResult>> CheckShiftDay(int shiftDayId, string userId = null, CancellationToken cancellationToken = default)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			var member = string.IsNullOrWhiteSpace(userId) ? UserId : userId;
			var self = string.Equals(member, UserId, StringComparison.OrdinalIgnoreCase);
			if (!self)
			{
				var access = await _labor.GetAccessAsync(DepartmentId, UserId);
				if (!access.IsMember || !access.CanViewOverrides)
					return NotFound();
			}
			var input = await _labor.BuildShiftDayInputAsync(DepartmentId, shiftDayId, member, self ? LaborRulePoints.SignUp : LaborRulePoints.Assign, cancellationToken);
			if (input == null)
				return NotFound();
			var gate = await _labor.GateAsync(new[] { input }, UserId, null, cancellationToken) ?? LaborRuleGate.Open;
			var item = gate.Items.FirstOrDefault();
			return Reply(new CheckLaborRulesResult
			{
				Data = new CheckLaborRulesResultData
				{
					IsBlocked = item?.Result?.IsBlocked ?? false,
					NeedsReason = item?.Result?.NeedsReason ?? false,
					CanOverride = item?.CanOverride ?? false,
					Findings = FindingsData(gate)
				}
			});
		}

		#endregion Opt-outs and overrides

		#region Helpers

		private async Task<bool> IsEnabledAsync() => await _labor.IsEnabledAsync(DepartmentId);

		private async Task<DateTime> TodayAsync() =>
			LaborRuleClock.For(await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false)).LocalDate(DateTime.UtcNow);

		private static bool TryDate(string value, out DateTime date) =>
			DateTime.TryParseExact((value ?? string.Empty).Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

		private static string Date(DateTime value) => value.ToString(DateFormat, CultureInfo.InvariantCulture);

		/// <summary>InvalidParameters → invalid_parameters.</summary>
		internal static string Code<T>(T value) where T : struct, Enum =>
			Regex.Replace(value.ToString(), "(?<!^)([A-Z])", "_$1").ToLowerInvariant();

		private static LaborRuleSetData SetData(LaborRuleSetView view) => new LaborRuleSetData
		{
			LaborRuleSetId = view.Set.LaborRuleSetId,
			Name = view.Set.Name,
			PackKey = view.Set.PackKey,
			Version = view.Set.Version,
			EffectiveFrom = Date(view.Set.EffectiveFrom),
			AppliesToClasses = LaborRulesService.ParseClasses(view.Set.AppliesToClasses).OrderBy(c => c).ToList(),
			IsActive = view.Set.IsActive,
			Rules = view.Rules.Select(r => new LaborRuleData
			{
				LaborRuleId = r.LaborRuleId,
				LaborRuleSetId = r.LaborRuleSetId,
				Kind = r.Kind,
				KindName = Enum.IsDefined(typeof(LaborRuleKinds), r.Kind) ? LaborRulesText.KindName(((LaborRuleKinds)r.Kind).ToString()) : null,
				Parameters = r.Parameters,
				Severity = r.Severity,
				AppliesAt = r.AppliesAt,
				IsActive = r.IsActive,
				SortOrder = r.SortOrder
			}).ToList()
		};

		/// <summary>One finding for the apps, with its text in the caller's language.</summary>
		public static LaborRuleFindingData FindingData(string userId, LaborRuleFinding finding)
		{
			var known = Enum.IsDefined(typeof(LaborRuleKinds), finding.Kind);
			var overlap = finding.Kind == LaborRuleBuiltInKinds.OverlappingShift;
			return new LaborRuleFindingData
			{
				UserId = userId,
				LaborRuleSetId = finding.LaborRuleSetId,
				RuleSetVersion = finding.RuleSetVersion,
				LaborRuleId = finding.LaborRuleId,
				Kind = finding.Kind,
				KindName = known ? LaborRulesText.KindName(((LaborRuleKinds)finding.Kind).ToString()) : overlap ? LaborRulesText.OverlapName() : null,
				Severity = finding.Severity,
				SeverityName = Enum.IsDefined(typeof(LaborRuleSeverities), finding.Severity) ? LaborRulesText.SeverityName(((LaborRuleSeverities)finding.Severity).ToString()) : null,
				Measured = finding.Measured,
				Limit = finding.Limit,
				WindowStartUtc = finding.WindowStartUtc,
				WindowEndUtc = finding.WindowEndUtc,
				Message = known ? LaborRulesText.Explain(((LaborRuleKinds)finding.Kind).ToString(), finding.Measured, finding.Limit)
					: overlap ? LaborRulesText.ExplainOverlap(finding.Detail, finding.Measured)
					: finding.Measure
			};
		}

		/// <summary>Every finding of a gate, most severe first.</summary>
		public static List<LaborRuleFindingData> FindingsData(LaborRuleGate gate) =>
			(gate?.Items ?? new List<LaborRuleGateItem>())
			.SelectMany(i => (i.Result?.Findings ?? new List<LaborRuleFinding>()).Select(f => (i.Input?.UserId, f)))
			.OrderByDescending(x => LaborRuleEvaluator.Rank(x.f.Severity))
			.Select(x => FindingData(x.UserId, x.f))
			.ToList();

		private async Task<LaborRulePreviewData> PreviewDataAsync(LaborRuleActivationPreview preview)
		{
			if (preview == null)
				return null;
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (preview.Members.Count > 0)
				foreach (var name in await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
					if (name != null && !string.IsNullOrWhiteSpace(name.UserId))
						names.TryAdd(name.UserId, name.Name);
			return new LaborRulePreviewData
			{
				Days = LaborRuleActivationPreview.Days,
				FromUtc = preview.FromUtc,
				ToUtc = preview.ToUtc,
				MembersChecked = preview.MembersChecked,
				ImpactedMembers = preview.ImpactedMembers,
				RosterUnavailable = preview.RosterUnavailable,
				Members = preview.Members.Select(m => new LaborRuleMemberImpactData
				{
					UserId = m.UserId,
					Name = names.TryGetValue(m.UserId ?? string.Empty, out var n) ? n : null,
					Findings = m.Findings.Select(f => FindingData(m.UserId, f)).ToList()
				}).ToList()
			};
		}

		private ActionResult<LaborRuleActionResult> ActionReply(LaborRuleErrors error, LaborRuleParameterErrors parameterError = LaborRuleParameterErrors.None, int? id = null,
			LaborRulePreviewData preview = null)
		{
			var success = error == LaborRuleErrors.None;
			var result = new LaborRuleActionResult
			{
				Data = new LaborRuleActionResultData
				{
					Success = success,
					Error = success ? null : Code(error),
					ParameterError = error == LaborRuleErrors.InvalidParameters && parameterError != LaborRuleParameterErrors.None ? Code(parameterError) : null,
					Id = success ? id : null,
					Preview = success ? preview : null
				},
				PageSize = 1,
				Status = success ? ResponseHelper.Success : ResponseHelper.Failure
			};
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private OkObjectResult Reply<T>(T result, int count = 1) where T : StandardApiResponseV4Base
		{
			result.PageSize = count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		#endregion Helpers
	}
}

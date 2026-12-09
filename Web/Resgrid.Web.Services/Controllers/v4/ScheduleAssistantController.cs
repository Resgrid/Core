using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;
using Resgrid.Web.Services.Models.v4.ScheduleAssistant;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM9 AI (Enhanced AI, VS29) for the apps: the callback assistant (a ranked shortlist of the members a callback for an open vacancy
	/// would offer the seat to, with a reason each and a draft offer message) and the schedule assistant (move-up, swap and fill proposals for
	/// the coverage look-ahead's gaps). Advisory only, never commits: the caller applies a draft through the existing routes
	/// (Vacancies/FillVacancy, Vacancies/StartCampaign, the shift day), which run their own checks. Every route is 404 unless the
	/// Ai.ScheduleAssistant flag, Ai.Enhanced and the Enhanced AI add-on are on; DraftCallback needs Manage Vacancies (150) as filling does,
	/// DraftSchedule the coverage look-ahead's scope (403 otherwise). A vacancy no longer open, or with a callback running, answers 409.
	/// Both drafts stop when the caller disconnects (nothing is written; the department's AI usage is settled apart from the request).
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class ScheduleAssistantController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private readonly IScheduleAssistantService _assistant;
		private readonly IVacancyService _vacancies;
		private readonly IShiftCoverageService _coverage;
		private readonly IDepartmentsService _departments;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ScheduleAssistant.ScheduleAssistant> _text;

		/// <summary>The callback and schedule assistant for the apps.</summary>
		public ScheduleAssistantController(IScheduleAssistantService assistant, IVacancyService vacancies, IShiftCoverageService coverage,
			IDepartmentsService departments, IStringLocalizer<Resgrid.Localization.Areas.User.ScheduleAssistant.ScheduleAssistant> text)
		{
			_assistant = assistant;
			_vacancies = vacancies;
			_coverage = coverage;
			_departments = departments;
			_text = text;
		}
		#endregion Members and Constructors

		/// <summary>What the caller may draft; 404 while the assistant is off for the department.</summary>
		[HttpGet("GetAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetScheduleAssistantAccessResult>> GetAccess()
		{
			if (!await _assistant.IsEnabledAsync(DepartmentId))
				return NotFound();

			var vacancyAccess = await _vacancies.IsEnabledAsync(DepartmentId) ? await _vacancies.GetAccessAsync(DepartmentId, UserId) : null;
			var coverageAccess = await _coverage.GetAccessAsync(DepartmentId, UserId);
			return Reply(new GetScheduleAssistantAccessResult
			{
				Data = new ScheduleAssistantAccessResultData
				{
					Enabled = true,
					CanDraftCallbacks = vacancyAccess?.CanManageAny == true,
					CanDraftSchedule = coverageAccess != null && coverageAccess.Enabled && coverageAccess.CanView
				}
			});
		}

		/// <summary>A ranked callback shortlist with a draft offer message for an open, not yet started vacancy without a running callback. Nothing is written.</summary>
		[HttpPost("DraftCallback")]
		[Resgrid.Web.Services.Filters.CancelOnClientDisconnect]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<DraftCallbackResult>> DraftCallback([FromBody] DraftCallbackInput input, CancellationToken cancellationToken)
		{
			if (!await _assistant.IsEnabledAsync(DepartmentId))
				return NotFound();
			if (input == null || input.StaffingVacancyId <= 0)
				return BadRequest("A vacancy is required.");

			var draft = await _assistant.DraftCallbackAsync(DepartmentId, input.StaffingVacancyId, UserId, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, cancellationToken);
			var refused = Refusal(draft?.Error ?? ScheduleAssistantErrors.NotFound);
			if (refused != null)
				return refused;

			var shortlist = draft.Shortlist ?? new List<CallbackAssistantCandidate>();
			var data = new DraftCallbackResultData
			{
				StaffingVacancyId = draft.StaffingVacancyId,
				AiUsed = draft.AiUsed,
				AiState = draft.AiState.ToString(),
				Notice = Notice(draft.AiState),
				EligibleCount = draft.EligibleCount,
				SkippedCount = draft.SkippedCount,
				DroppedKeys = draft.DroppedKeys,
				DraftMessage = shortlist.Count == 0 || draft.Vacancy == null ? null : await OfferMessageAsync(draft.Vacancy),
				GeneratedOn = Utc(draft.GeneratedOnUtc),
				Shortlist = shortlist.Select(c => new CallbackAssistantCandidateResultData
				{
					Rank = c.Rank,
					UserId = c.UserId,
					Name = c.Name,
					CampaignPosition = c.CampaignPosition,
					AvailableWholeWindow = c.AvailableWholeWindow,
					InVacancyGroup = c.InVacancyGroup,
					LaborWarning = c.LaborWarning,
					RecentHours = c.RecentHours,
					AiReason = c.AiReason
				}).ToList()
			};
			return Reply(new DraftCallbackResult { Data = data }, data.Shortlist.Count);
		}

		/// <summary>Move-up, swap and fill proposals for the coverage gaps of the next days (1–28, default 14), optionally for one group. Nothing is written.</summary>
		[HttpPost("DraftSchedule")]
		[Resgrid.Web.Services.Filters.CancelOnClientDisconnect]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<DraftScheduleResult>> DraftSchedule([FromBody] DraftScheduleInput input, CancellationToken cancellationToken)
		{
			if (!await _assistant.IsEnabledAsync(DepartmentId))
				return NotFound();
			input ??= new DraftScheduleInput();
			if (input.Days.HasValue && (input.Days.Value < 1 || input.Days.Value > ScheduleAssistantRules.MaxDays))
				return BadRequest("Days must be 1 to " + ScheduleAssistantRules.MaxDays.ToString(CultureInfo.InvariantCulture) + ".");

			var draft = await _assistant.DraftScheduleAsync(DepartmentId, UserId, ScheduleAssistantRules.ClampDays(input.Days), input.GroupId,
				CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, cancellationToken);
			var refused = Refusal(draft?.Error ?? ScheduleAssistantErrors.NotAllowed);
			if (refused != null)
				return refused;

			var data = new DraftScheduleResultData
			{
				AiUsed = draft.AiUsed,
				AiState = draft.AiState.ToString(),
				Notice = Notice(draft.AiState),
				GapsFound = draft.GapsFound,
				DroppedKeys = draft.DroppedKeys,
				GeneratedOn = Utc(draft.GeneratedOnUtc),
				Gaps = (draft.Gaps ?? new List<ScheduleGapDraft>()).Select(g => new ScheduleGapResultData
				{
					ShiftDayId = g.Need.ShiftDayId,
					ShiftId = g.Need.ShiftId,
					ShiftName = g.Need.ShiftName ?? Name(draft.ShiftNames, g.Need.ShiftId),
					Kind = g.Need.Kind,
					GroupId = g.Need.GroupId,
					GroupName = g.Need.GroupName ?? Name(draft.GroupNames, g.Need.GroupId),
					RoleId = g.Need.RoleId,
					RoleName = g.Need.RoleName,
					ShiftPositionId = g.Need.ShiftPositionId,
					PositionName = g.Need.PositionName,
					Required = g.Need.Required,
					Filled = g.Need.Filled,
					Shortfall = g.Need.Shortfall,
					StartsOn = Utc(g.Need.StartsOnUtc),
					EndsOn = Utc(g.Need.EndsOnUtc),
					StaffingVacancyId = g.VacancyId,
					Proposals = (g.Proposals ?? new List<ScheduleProposal>()).Select(p => new ScheduleProposalResultData
					{
						Rank = p.Rank,
						Kind = p.Kind.ToString(),
						UserId = p.UserId,
						Name = p.Name,
						SourceShiftDayId = p.SourceShiftDayId,
						SourceShiftId = p.SourceShiftId,
						SourceShiftName = Name(draft.ShiftNames, p.SourceShiftId),
						SourceGroupId = p.SourceGroupId,
						SourceGroupName = Name(draft.GroupNames, p.SourceGroupId),
						SourceStartsOn = p.SourceStartsOnUtc.HasValue ? Utc(p.SourceStartsOnUtc.Value) : null,
						SourceEndsOn = p.SourceEndsOnUtc.HasValue ? Utc(p.SourceEndsOnUtc.Value) : null,
						ExtraHours = p.ExtraHours,
						AvailableWholeWindow = p.AvailableWholeWindow,
						LaborWarning = p.LaborWarning,
						CertificationWarning = p.CertificationWarning,
						RecentHours = p.RecentHours,
						AiReason = p.AiReason
					}).ToList()
				}).ToList()
			};
			return Reply(new DraftScheduleResult { Data = data }, data.Gaps.Count);
		}

		#region Helpers
		/// <summary>404 when off or not found, 403 without the right, 409 when the vacancy or roster is not in a state to draft from; null to go on.</summary>
		private ActionResult Refusal(ScheduleAssistantErrors error) => error switch
		{
			ScheduleAssistantErrors.None => null,
			ScheduleAssistantErrors.NotEntitled => NotFound(),
			ScheduleAssistantErrors.Disabled => NotFound(),
			ScheduleAssistantErrors.NotFound => NotFound(),
			ScheduleAssistantErrors.NotAllowed => Forbid(),
			_ => Conflict(error.ToString())
		};

		private string Notice(ScheduleAssistantAiStates state) => state switch
		{
			ScheduleAssistantAiStates.Drafted => _text["AdvisoryNotice"].Value,
			ScheduleAssistantAiStates.NothingToRank => null,
			_ => _text["State." + state].Value
		};

		/// <summary>
		/// The offer message: the localized template with the seat's window in department-local time. Never written by the model, so it names
		/// nobody (free text cannot be checked for names).
		/// </summary>
		private async Task<string> OfferMessageAsync(StaffingVacancy vacancy)
		{
			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			var culture = CultureInfo.CurrentCulture;
			var window = Moment(vacancy.StartsOnUtc, department, culture) + " – " + Moment(vacancy.EndsOnUtc, department, culture);
			var template = _text["MessageTemplate"].Value ?? string.Empty;
			try
			{
				return string.Format(culture, template, window);
			}
			catch (FormatException)
			{
				return template;
			}
		}

		private static string Moment(DateTime utc, Department department, CultureInfo culture)
		{
			if (utc == default)
				return string.Empty;
			var local = department == null ? DateTime.SpecifyKind(utc, DateTimeKind.Utc) : DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department);
			return local.ToString("ddd", culture) + " " + local.ToString("d", culture) + " " +
			       local.ToString(department?.Use24HourTime == true ? "HH:mm" : "h:mm tt", culture);
		}

		private static string Name(Dictionary<int, string> names, int? id) =>
			id.HasValue && names != null && names.TryGetValue(id.Value, out var name) ? name : null;

		private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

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

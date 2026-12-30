using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Providers.Claims;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts SM9 AI (Enhanced AI, VS29): the "Ask the assistant" panels on the vacancy detail page (ShiftCallbacks/Details) and the coverage
	/// look-ahead (ShiftCoverage/Index) post here and get JSON back. Advisory only, never commits: <see cref="IScheduleAssistantService"/> reads
	/// and drafts; every action a draft suggests is a link to (or, for a fill by hand, a form posting to) the existing page that applies it, which
	/// runs its own checks. Every route 404s unless the Ai.ScheduleAssistant flag, Ai.Enhanced and the Enhanced AI add-on are on for the
	/// department; the callback draft needs Manage Vacancies (150) as filling does, the schedule draft the coverage page's own scope. Both
	/// drafts stop when the browser goes away (nothing is written; the department's AI usage is settled apart from the request).
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	public sealed class ScheduleAssistantController : SecureBaseController
	{
		private readonly IScheduleAssistantService _assistant;
		private readonly IVacancyService _vacancies;
		private readonly IDepartmentsService _departments;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ScheduleAssistant.ScheduleAssistant> _text;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftCoverage.ShiftCoverage> _coverageText;

		public ScheduleAssistantController(IScheduleAssistantService assistant, IVacancyService vacancies, IDepartmentsService departments,
			IStringLocalizer<Resgrid.Localization.Areas.User.ScheduleAssistant.ScheduleAssistant> text,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftCoverage.ShiftCoverage> coverageText)
		{
			_assistant = assistant;
			_vacancies = vacancies;
			_departments = departments;
			_text = text;
			_coverageText = coverageText;
		}

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			if (!await _assistant.IsEnabledAsync(DepartmentId))
			{
				context.Result = NotFound();
				return;
			}

			await next();
		}

		/// <summary>The ranked callback shortlist for one open vacancy, with a draft offer message (JSON; nothing is written).</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Resgrid.Web.Filters.CancelOnClientDisconnect]
		public async Task<IActionResult> Callback(int id, CancellationToken cancellationToken)
		{
			var draft = await _assistant.DraftCallbackAsync(DepartmentId, id, UserId, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, cancellationToken);
			if (draft == null || draft.Error == ScheduleAssistantErrors.NotEntitled)
				return NotFound();
			if (draft.Error != ScheduleAssistantErrors.None)
				return Json(new { ok = false, error = Text("Err." + draft.Error) });

			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			var culture = CultureInfo.CurrentCulture;
			var shown = draft.Shortlist ?? new List<CallbackAssistantCandidate>();
			return Json(new
			{
				ok = true,
				ai = draft.AiUsed,
				label = draft.AiUsed ? Text("AiLabel") : Text("StandardLabel"),
				note = Note(draft.AiState),
				dropped = draft.DroppedKeys > 0 ? Format(Text("Dropped"), culture, draft.DroppedKeys) : null,
				summary = shown.Count == 0 ? null : Format(Text("Summary.Callback"), culture, draft.EligibleCount, draft.SkippedCount, shown.Count),
				empty = shown.Count == 0 ? Text("NoCandidates") : null,
				candidates = shown.Select(c => new
				{
					rank = c.Rank,
					name = string.IsNullOrWhiteSpace(c.Name) ? Text("UnknownMember") : c.Name,
					member = c.UserId,
					facts = CandidateFacts(c, culture),
					reason = c.AiReason
				}).ToList(),
				// The offer is the localized template with the seat's window, never text the model wrote (free text cannot be checked for names).
				message = shown.Count == 0 || draft.Vacancy == null ? null
					: Format(Text("MessageTemplate"), culture, Window(draft.Vacancy.StartsOnUtc, draft.Vacancy.EndsOnUtc, department, culture))
			});
		}

		/// <summary>Proposals for the look-ahead's coverage gaps (JSON; nothing is written). <paramref name="days"/> and <paramref name="groupId"/> are the page's own filter.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Resgrid.Web.Filters.CancelOnClientDisconnect]
		public async Task<IActionResult> Schedule(int? days, int? groupId, CancellationToken cancellationToken)
		{
			var span = ScheduleAssistantRules.ClampDays(days);
			var draft = await _assistant.DraftScheduleAsync(DepartmentId, UserId, span, groupId, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, cancellationToken);
			if (draft == null || draft.Error == ScheduleAssistantErrors.NotEntitled)
				return NotFound();
			if (draft.Error != ScheduleAssistantErrors.None)
				return Json(new { ok = false, error = Text("Err." + draft.Error) });

			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			var culture = CultureInfo.CurrentCulture;
			var canOpenVacancies = await CanManageVacanciesAsync();
			var gaps = draft.Gaps ?? new List<ScheduleGapDraft>();
			var proposals = gaps.Sum(g => g.Proposals?.Count ?? 0);
			return Json(new
			{
				ok = true,
				ai = draft.AiUsed,
				label = draft.AiUsed ? Text("AiLabel") : Text("StandardLabel"),
				note = Note(draft.AiState),
				dropped = draft.DroppedKeys > 0 ? Format(Text("Dropped"), culture, draft.DroppedKeys) : null,
				summary = gaps.Count == 0 ? null : Format(Text("Summary.Schedule"), culture, draft.GapsFound, gaps.Count),
				// The assistant's own span (at most ScheduleAssistantRules.MaxDays), which can be shorter than the page's.
				empty = draft.GapsFound == 0 ? Format(Text("NoGaps"), culture, span) : proposals == 0 ? Text("NoProposals") : null,
				gaps = gaps.Select(g => GapJson(g, draft, department, culture, canOpenVacancies)).ToList()
			});
		}

		// ---------------------------------------------------------------- shaping

		private object GapJson(ScheduleGapDraft gap, ScheduleAssistantDraft draft, Department department, CultureInfo culture, bool canOpenVacancies)
		{
			var need = gap.Need;
			var shiftName = need.ShiftName ?? (draft.ShiftNames.TryGetValue(need.ShiftId, out var s) ? s : null) ?? Format(_coverageText["UnknownShift"].Value, culture, need.ShiftId);
			var groupName = need.GroupId.HasValue
				? need.GroupName ?? (draft.GroupNames.TryGetValue(need.GroupId.Value, out var g) ? g : null) ?? Format(_coverageText["UnknownGroup"].Value, culture, need.GroupId.Value)
				: Text("NoGroup");
			var links = new List<object> { Link(Text("Link.OpenDay"), Url.Action("Day", "ShiftWorkspace", new { area = "User", shiftDayId = need.ShiftDayId })) };
			if (gap.VacancyId.HasValue)
			{
				links.Add(Link(Text("Link.OpenVacancy"), Url.Action("Details", "ShiftCallbacks", new { area = "User", id = gap.VacancyId.Value })));
				links.Add(Link(Text("Link.StartCallback"), Url.Action("Start", "ShiftCallbacks", new { area = "User", id = gap.VacancyId.Value })));
			}
			else if (canOpenVacancies)
				links.Add(Link(Text("Link.NewVacancy"), Url.Action("New", "ShiftCallbacks", new { area = "User", shiftDayId = need.ShiftDayId })));

			return new
			{
				title = Moment(need.StartsOnUtc, department, culture) + " · " + shiftName + " · " + groupName,
				need = ShiftCoverageController.KindText(need.Kind, CoverageText) + ": " +
				       ShiftCoverageController.NeedName(need.Kind, need.RoleId, need.RoleName, need.ShiftPositionId, need.PositionName, CoverageText, culture),
				shortBy = Format(Text("ShortBy"), culture, need.Shortfall),
				links,
				empty = (gap.Proposals?.Count ?? 0) == 0 ? Text("NoProposalsForGap") : null,
				proposals = (gap.Proposals ?? new List<ScheduleProposal>()).Select(p => new
				{
					rank = p.Rank,
					kind = Text("Kind." + p.Kind),
					name = string.IsNullOrWhiteSpace(p.Name) ? Text("UnknownMember") : p.Name,
					detail = ProposalDetail(p, draft, department, culture),
					facts = ProposalFacts(p, culture),
					reason = p.AiReason,
					links = ProposalLinks(p, gap)
				}).ToList()
			};
		}

		private string ProposalDetail(ScheduleProposal p, ScheduleAssistantDraft draft, Department department, CultureInfo culture)
		{
			if (p.Kind == ScheduleProposalKinds.Fill)
				return Text("Proposal.Fill");
			var shift = p.SourceShiftId.HasValue && draft.ShiftNames.TryGetValue(p.SourceShiftId.Value, out var s) ? s : null;
			var group = p.SourceGroupId.HasValue && draft.GroupNames.TryGetValue(p.SourceGroupId.Value, out var g) ? g : null;
			var where = string.Join(" · ", new[] { shift, group, p.SourceStartsOnUtc.HasValue ? Moment(p.SourceStartsOnUtc.Value, department, culture) : null }
				.Where(x => !string.IsNullOrWhiteSpace(x)));
			return Format(Text(p.Kind == ScheduleProposalKinds.MoveUp ? "Proposal.MoveUp" : "Proposal.Swap"), culture, where);
		}

		private List<object> ProposalLinks(ScheduleProposal p, ScheduleGapDraft gap)
		{
			var links = new List<object>();
			if (p.SourceShiftDayId.HasValue)
				links.Add(Link(Text("Link.OpenSourceDay"), Url.Action("Day", "ShiftWorkspace", new { area = "User", shiftDayId = p.SourceShiftDayId.Value })));
			if (p.Kind == ScheduleProposalKinds.Fill && gap.VacancyId.HasValue)
				links.Add(Link(Text("Link.FillVacancy"), Url.Action("Fill", "ShiftCallbacks", new { area = "User", id = gap.VacancyId.Value })));
			return links;
		}

		private List<string> CandidateFacts(CallbackAssistantCandidate c, CultureInfo culture)
		{
			var facts = new List<string> { Format(Text("Fact.CampaignOrder"), culture, c.CampaignPosition) };
			if (c.AvailableWholeWindow)
				facts.Add(Text("Fact.AvailableWhole"));
			if (c.InVacancyGroup)
				facts.Add(Text("Fact.InGroup"));
			if (c.LaborWarning)
				facts.Add(Text("Fact.LaborWarning"));
			if (c.RecentHours.HasValue)
				facts.Add(Format(Text("Fact.RecentHours"), culture, c.RecentHours.Value.ToString("0.#", culture), ScheduleAssistantRules.HoursLookBackDays));
			return facts;
		}

		private List<string> ProposalFacts(ScheduleProposal p, CultureInfo culture)
		{
			var facts = new List<string>();
			if (p.Kind == ScheduleProposalKinds.Swap && p.ExtraHours > 0)
				facts.Add(Format(Text("Fact.ExtraHours"), culture, p.ExtraHours.ToString("0.#", culture)));
			if (p.AvailableWholeWindow)
				facts.Add(Text("Fact.AvailableWhole"));
			if (p.LaborWarning)
				facts.Add(Text("Fact.LaborWarning"));
			if (p.CertificationWarning)
				facts.Add(Text("Fact.CertificationWarning"));
			if (p.RecentHours.HasValue)
				facts.Add(Format(Text("Fact.RecentHours"), culture, p.RecentHours.Value.ToString("0.#", culture), ScheduleAssistantRules.HoursLookBackDays));
			return facts;
		}

		/// <summary>The AI draft notice when the model's order was used, else why the standard order is shown (null when there was nothing to order).</summary>
		private string Note(ScheduleAssistantAiStates state) => state switch
		{
			ScheduleAssistantAiStates.Drafted => Text("AdvisoryNotice"),
			ScheduleAssistantAiStates.NothingToRank => null,
			_ => Text("State." + state)
		};

		private async Task<bool> CanManageVacanciesAsync()
		{
			try
			{
				return await _vacancies.IsEnabledAsync(DepartmentId) && (await _vacancies.GetAccessAsync(DepartmentId, UserId))?.CanManageAny == true;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Schedule assistant: vacancy access could not be read; no new vacancy link is shown.");
				return false;
			}
		}

		private static object Link(string text, string url) => new { text, url };

		private string Text(string key) => _text[key].Value;

		private string CoverageText(string key) => _coverageText[key].Value;

		private static string Window(DateTime startsUtc, DateTime endsUtc, Department department, CultureInfo culture) =>
			Moment(startsUtc, department, culture) + " – " + Moment(endsUtc, department, culture);

		private static string Moment(DateTime utc, Department department, CultureInfo culture)
		{
			if (utc == default)
				return string.Empty;
			var local = department == null ? DateTime.SpecifyKind(utc, DateTimeKind.Utc) : DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department);
			return local.ToString("ddd", CultureInfo.CurrentUICulture) + " " + local.ToString("d", culture) + " " +
			       local.ToString(department?.Use24HourTime == true ? "HH:mm" : "h:mm tt", culture);
		}

		private static string Format(string text, CultureInfo culture, params object[] args)
		{
			try
			{
				return string.Format(culture, text ?? string.Empty, args);
			}
			catch (FormatException)
			{
				return text;
			}
		}
	}
}

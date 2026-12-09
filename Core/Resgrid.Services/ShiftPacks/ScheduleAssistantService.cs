using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Ai;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Llm;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.AiDispatch;
using Resgrid.Model.Coverage;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Model.Vacancies;

namespace Resgrid.Services.ShiftPacks
{
	/// <summary>
	/// The Shifts SM9 callback and schedule assistant (Enhanced AI, VS29; <see cref="IScheduleAssistantService"/>). Advisory only, never
	/// commits: every dependency is read, never written. The callback shortlist is the SM5 campaign preview's own candidates (qualification,
	/// leave, roster, availability, reachability and labor rules already applied), with hours on duty from the roster; the schedule proposals
	/// come from the SM4 look-ahead's gaps, the roster (who is on duty, which groups stay covered), availability, leave, role coverage,
	/// certifications and the labor rule check. The operator's model then orders and explains among those items only: it sees anonymous keys
	/// (C1.., P1.., G1..), role names (department configuration labels) and operational facts, never a name, user id, contact, health or
	/// protected field; keys it invents are dropped and every reason and message is validated. When the model cannot run (not configured, no
	/// budget, busy, down, invalid answer) the deterministic order is returned with the reason. Usage is metered on the department's Enhanced
	/// AI budget (feature <see cref="ScheduleAssistantRules.Feature"/>), and failed inference is not charged.
	/// </summary>
	public sealed class ScheduleAssistantService : IScheduleAssistantService
	{
		/// <summary>Tokens reserved per draft (the prompt holds at most 15 candidates or 24 ranked proposals).</summary>
		public const int ReservedTokens = 8192;

		public const int MaxOutputTokens = 2048;

		/// <summary>How long a person waits for the model before the deterministic order is shown.</summary>
		public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(45);

		/// <summary>How long the draft waits for an inference slot (the budget read and the admission transaction included).</summary>
		public const int AdmissionWaitSeconds = 8;

		/// <summary>How long settling the ledger may take, apart from the request (a client that went away does not abandon it).</summary>
		public static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(5);

		/// <summary>Attempts at the (idempotent) ledger completion before the reservation is left charged.</summary>
		public const int SettleAttempts = 3;

		private static readonly Regex MemberKeys = new Regex(@"\bC\d{1,3}\b", RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

		private readonly IEnhancedAiAccessService _enhancedAi;
		private readonly IFeatureToggleService _flags;
		private readonly IVacancyService _vacancies;
		private readonly IShiftCoverageService _coverage;
		private readonly IRosterService _roster;
		private readonly IMemberAvailabilityService _availability;
		private readonly ILaborRulesService _labor;
		private readonly IMemberLeaveService _leave;
		private readonly IShiftPositionsService _positions;
		private readonly ICertificationService _certifications;
		private readonly IDepartmentsService _departments;
		private readonly IPersonnelRolesService _roles;
		private readonly IAiUsageMeter _usage;
		private readonly IAiBackgroundAdmission _admission;
		private readonly Lazy<ILlmClient> _client;
		private readonly TimeProvider _clock;

		public ScheduleAssistantService(IEnhancedAiAccessService enhancedAi, IFeatureToggleService flags, IVacancyService vacancies, IShiftCoverageService coverage,
			IRosterService roster, IMemberAvailabilityService availability, ILaborRulesService labor, IMemberLeaveService leave, IShiftPositionsService positions,
			ICertificationService certifications, IDepartmentsService departments, IPersonnelRolesService roles, IAiUsageMeter usage,
			IAiBackgroundAdmission admission, Lazy<ILlmClient> client, TimeProvider clock)
		{
			_enhancedAi = enhancedAi;
			_flags = flags;
			_vacancies = vacancies;
			_coverage = coverage;
			_roster = roster;
			_availability = availability;
			_labor = labor;
			_leave = leave;
			_positions = positions;
			_certifications = certifications;
			_departments = departments;
			_roles = roles;
			_usage = usage;
			_admission = admission;
			_client = client;
			_clock = clock ?? TimeProvider.System;
		}

		private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

		#region Gate

		public async Task<bool> IsEnabledAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;
			try
			{
				return AiOperatorSettings.IsListedDepartment(AiConfig.SelfHostedDepartmentIds, departmentId)
					? await _enhancedAi.IsEnabledAsync(departmentId) && (await _flags.EvaluateFreshAsync(FeatureFlagKeys.AiScheduleAssistant, departmentId))?.IsEnabled == true
					: await _enhancedAi.CanUseAsync(departmentId, FeatureFlagKeys.AiScheduleAssistant);
			}
			catch (Exception ex)
			{
				// Unknown entitlement is never entitlement: the panel stays hidden.
				Logging.LogException(ex, $"Schedule assistant availability could not be read for department {departmentId}.");
				return false;
			}
		}

		/// <summary>The operator's generative model is a valid, reviewed, pinned endpoint (the shared Enhanced AI rule).</summary>
		public static bool OperatorConfigured() => Intake.IntakeConversationAssistant.OperatorConfigured();

		#endregion Gate

		#region Callback assistant

		public async Task<CallbackAssistantDraft> DraftCallbackAsync(int departmentId, int staffingVacancyId, string userId, string language,
			CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(userId) || !await IsEnabledAsync(departmentId))
				return CallbackAssistantDraft.Fail(ScheduleAssistantErrors.NotEntitled, staffingVacancyId);
			if (!await _vacancies.IsEnabledAsync(departmentId))
				return CallbackAssistantDraft.Fail(ScheduleAssistantErrors.Disabled, staffingVacancyId);
			var access = await _vacancies.GetAccessAsync(departmentId, userId);
			if (access == null || !access.CanManageAny)
				return CallbackAssistantDraft.Fail(ScheduleAssistantErrors.NotAllowed, staffingVacancyId);

			// The vacancy as the member may manage it (the group lock applies), then the campaign's own candidate evaluation (no writes).
			var detail = await _vacancies.GetVacancyAsync(departmentId, staffingVacancyId, userId);
			if (detail?.Vacancy == null || detail.Vacancy.DepartmentId != departmentId)
				return CallbackAssistantDraft.Fail(ScheduleAssistantErrors.NotFound, staffingVacancyId);
			var vacancy = detail.Vacancy;

			var preview = await _vacancies.PreviewCampaignAsync(departmentId, staffingVacancyId, new CampaignOptions(), userId, cancellationToken);
			if (preview == null || !preview.Succeeded || preview.Value == null)
				return CallbackAssistantDraft.Fail(ErrorFor(preview?.Error ?? VacancyErrors.NotFound), staffingVacancyId);

			var now = UtcNow;
			var draft = new CallbackAssistantDraft { StaffingVacancyId = staffingVacancyId, Vacancy = vacancy, GeneratedOnUtc = now };
			var eligible = (preview.Value.Candidates ?? new List<CampaignCandidate>()).Where(c => c != null && !c.IsSkipped && !string.IsNullOrWhiteSpace(c.UserId)).ToList();
			draft.EligibleCount = eligible.Count;
			draft.SkippedCount = (preview.Value.Skipped ?? new List<CampaignCandidate>()).Count;
			if (eligible.Count == 0)
			{
				draft.AiState = ScheduleAssistantAiStates.NothingToRank;
				return draft;
			}

			var hours = await RecentHoursAsync(departmentId, now, cancellationToken);
			var shortlist = eligible.Take(ScheduleAssistantRules.MaxCallbackCandidates).Select((c, i) => new CallbackAssistantCandidate
			{
				Key = ScheduleAssistantRules.CandidateKey(i),
				UserId = c.UserId,
				Name = c.Name,
				CampaignPosition = c.ListPosition > 0 ? c.ListPosition : i + 1,
				AvailableWholeWindow = c.AvailableWholeWindow,
				InVacancyGroup = c.InVacancyGroup,
				LaborWarning = c.LaborWarning,
				RecentHours = hours == null ? (double?)null : hours.TryGetValue(c.UserId, out var h) ? h : 0
			}).ToList();

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var seatFacts = SeatFacts(vacancy, await SeatRoleNameAsync(vacancy), department, eligible.Count);
			var items = shortlist.Select(c => new AiAssistantItem(c.Key, CandidateFacts(c))).ToList();
			var messages = AiScheduleAssistantPrompt.CallbackMessages(seatFacts, items, language);
			var (answer, state) = await AskAsync(departmentId, messages, AiScheduleAssistantPrompt.Tool(true, items.Count), result =>
			{
				using var document = AiScheduleAssistantPrompt.Parse(result, true);
				return AiScheduleAssistantPrompt.ValidateCallback(document, seatFacts, items);
			}, cancellationToken);

			draft.AiState = state;
			if (answer != null)
			{
				var names = shortlist.ToDictionary(c => c.Key, c => c.Name, StringComparer.Ordinal);
				var reasons = answer.Order.GroupBy(o => o.Key).ToDictionary(g => g.Key, g => g.First().Reason, StringComparer.Ordinal);
				shortlist = ScheduleAssistantRules.ApplyOrder(shortlist, answer.Order.Select(o => o.Key), c => c.Key);
				foreach (var candidate in shortlist)
					candidate.AiReason = reasons.TryGetValue(candidate.Key, out var reason) ? MapKeys(reason, names) : null;
				draft.DroppedKeys = answer.Dropped;
			}

			for (var i = 0; i < shortlist.Count; i++)
				shortlist[i].Rank = i + 1;
			draft.Shortlist = shortlist;
			return draft;
		}

		private static ScheduleAssistantErrors ErrorFor(VacancyErrors error) => error switch
		{
			VacancyErrors.Disabled => ScheduleAssistantErrors.Disabled,
			VacancyErrors.NotAllowed => ScheduleAssistantErrors.NotAllowed,
			VacancyErrors.NotFound => ScheduleAssistantErrors.NotFound,
			VacancyErrors.CampaignRunning => ScheduleAssistantErrors.CampaignRunning,
			VacancyErrors.RosterUnavailable => ScheduleAssistantErrors.RosterUnavailable,
			_ => ScheduleAssistantErrors.NotOpen
		};

		/// <summary>The seat's role: the vacancy's, else its position's required role. Null for "any member".</summary>
		private async Task<string> SeatRoleNameAsync(StaffingVacancy vacancy)
		{
			var roleId = vacancy.RoleId;
			if (!roleId.HasValue && vacancy.ShiftPositionId.HasValue && vacancy.ShiftId.HasValue)
				roleId = (await _positions.GetPositionsAsync(vacancy.DepartmentId, vacancy.ShiftId.Value) ?? new List<ShiftPosition>())
					.FirstOrDefault(p => p != null && p.ShiftPositionId == vacancy.ShiftPositionId.Value)?.RequiredRoleId;
			if (!roleId.HasValue)
				return null;
			return (await _roles.GetRolesForDepartmentAsync(vacancy.DepartmentId) ?? new List<PersonnelRole>())
				.FirstOrDefault(r => r != null && r.PersonnelRoleId == roleId.Value)?.Name?.Trim();
		}

		/// <summary>What the model is told about the seat: its role (a configuration label), when it runs in department-local time, its cause.</summary>
		public static string SeatFacts(StaffingVacancy vacancy, string roleName, Department department, int eligible)
		{
			var hours = Math.Round((vacancy.EndsOnUtc - vacancy.StartsOnUtc).TotalHours, 1);
			var cause = Enum.IsDefined(typeof(VacancyCauses), vacancy.Cause) ? ((VacancyCauses)vacancy.Cause).ToString().ToLowerInvariant() : "unspecified";
			return "seat role: " + (string.IsNullOrWhiteSpace(roleName) ? "any role" : Cap(roleName, 60)) +
			       "; starts: " + Local(vacancy.StartsOnUtc, department) + "; ends: " + Local(vacancy.EndsOnUtc, department) + " (department local time)" +
			       "; length: " + hours.ToString("0.#", CultureInfo.InvariantCulture) + " hours; cause: " + cause +
			       "; members eligible: " + eligible.ToString(CultureInfo.InvariantCulture);
		}

		/// <summary>One candidate's facts: flags from the campaign's checks and hours on duty. Never a name or id.</summary>
		public static string CandidateFacts(CallbackAssistantCandidate c) =>
			"available for the whole window: " + YesNo(c.AvailableWholeWindow) +
			"; in the seat's group: " + YesNo(c.InVacancyGroup) +
			"; labor rule warning: " + YesNo(c.LaborWarning) +
			"; hours on duty in the last " + ScheduleAssistantRules.HoursLookBackDays.ToString(CultureInfo.InvariantCulture) + " days: " + Hours(c.RecentHours) +
			"; callback order: " + c.CampaignPosition.ToString(CultureInfo.InvariantCulture);

		#endregion Callback assistant

		#region Schedule assistant

		private sealed class WindowFacts
		{
			public bool Read { get; set; }
			public HashSet<string> OnLeave { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			public HashSet<string> Unavailable { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			public HashSet<string> AvailableWhole { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		}

		public async Task<ScheduleAssistantDraft> DraftScheduleAsync(int departmentId, string userId, int days, int? groupId, string language,
			CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(userId) || !await IsEnabledAsync(departmentId))
				return ScheduleAssistantDraft.Fail(ScheduleAssistantErrors.NotEntitled);
			var access = await _coverage.GetAccessAsync(departmentId, userId);
			if (access == null || !access.Enabled)
				return ScheduleAssistantDraft.Fail(ScheduleAssistantErrors.Disabled);
			if (!access.CanView)
				return ScheduleAssistantDraft.Fail(ScheduleAssistantErrors.NotAllowed);

			var span = ScheduleAssistantRules.ClampDays(days);
			ShiftCoverageLookAhead lookAhead;
			try
			{
				lookAhead = await _coverage.GetLookAheadAsync(departmentId, userId, span, groupId, cancellationToken);
			}
			catch (RosterUnavailableException)
			{
				return ScheduleAssistantDraft.Fail(ScheduleAssistantErrors.RosterUnavailable);
			}
			if (lookAhead == null)
				return ScheduleAssistantDraft.Fail(ScheduleAssistantErrors.NotAllowed);

			var now = UtcNow;
			var short_ = (lookAhead.Needs ?? new List<ShiftCoverageNeed>()).Where(n => n != null && n.Shortfall > 0).ToList();
			var draft = new ScheduleAssistantDraft
			{
				FromLocal = lookAhead.FromLocal,
				ToLocal = lookAhead.ToLocal,
				GapsFound = short_.Count,
				GeneratedOnUtc = now,
				ShiftNames = new Dictionary<int, string>(lookAhead.ShiftNames ?? new Dictionary<int, string>()),
				GroupNames = new Dictionary<int, string>(lookAhead.GroupNames ?? new Dictionary<int, string>())
			};
			var needs = short_.Where(n => n.StartsOnUtc > now).OrderBy(n => n.StartsOnUtc).ThenBy(n => n.ShiftDayId).ThenBy(n => n.Kind)
				.Take(ScheduleAssistantRules.MaxGaps).ToList();
			if (needs.Count == 0)
			{
				draft.AiState = ScheduleAssistantAiStates.NothingToRank;
				return draft;
			}

			// One roster read: the look-back for hours on duty and the days ahead for who is on, which groups can spare whom, and swap sources.
			var lookBack = now.AddDays(-ScheduleAssistantRules.HoursLookBackDays);
			var horizon = new[] { needs.Max(n => n.EndsOnUtc), now.AddDays(span + 1) }.Max();
			RosterWindow window;
			try
			{
				window = await _roster.ResolveAsync(departmentId, lookBack, horizon, new RosterResolveOptions { NowUtc = now }, cancellationToken);
			}
			catch (RosterUnavailableException)
			{
				return ScheduleAssistantDraft.Fail(ScheduleAssistantErrors.RosterUnavailable);
			}

			var segments = (window?.Segments ?? new List<RosterSegment>()).Where(s => s != null && !string.IsNullOrWhiteSpace(s.UserId)).ToList();
			var schedules = (window?.Schedules ?? new List<ShiftDaySchedule>()).Where(s => s?.Day != null)
				.GroupBy(s => s.Day.ShiftDayId).ToDictionary(g => g.Key, g => g.First());
			foreach (var schedule in schedules.Values.Where(s => s.Shift != null && !string.IsNullOrWhiteSpace(s.Shift.Name)))
				draft.ShiftNames.TryAdd(schedule.Shift.ShiftId, schedule.Shift.Name);
			var hours = ScheduleAssistantRules.HoursOnDuty(segments, lookBack, now);
			// Shift-day segments: the source of a move-up or swap (it names the day the member leaves).
			var ahead = segments.Where(s => s.IsOnDuty && s.ShiftDayId.HasValue && s.EndsOnUtc > now).ToList();
			// Everyone on duty ahead, static (unit) crews included: they carry a workshift day rather than a shift day, and still make a member busy.
			var onDutyAhead = segments.Where(s => s.IsOnDuty && s.EndsOnUtc > now).ToList();

			var active = await _departments.GetActiveMemberUserIdsAsync(departmentId) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var activeSet = new HashSet<string>(active.Where(u => !string.IsNullOrWhiteSpace(u)), StringComparer.OrdinalIgnoreCase);
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var person in await _departments.GetAllPersonnelNamesForDepartmentAsync(departmentId) ?? new List<PersonName>())
				if (person != null && !string.IsNullOrWhiteSpace(person.UserId))
					names.TryAdd(person.UserId, person.Name);
			var rolesByUser = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
			foreach (var pair in await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, List<PersonnelRole>>())
				if (!string.IsNullOrWhiteSpace(pair.Key))
					rolesByUser[pair.Key] = new HashSet<int>((pair.Value ?? new List<PersonnelRole>()).Where(r => r != null).Select(r => r.PersonnelRoleId));
			var coverages = needs.Any(n => n.RoleId.HasValue) ? await _positions.GetCoveragesAsync(departmentId) ?? new List<PersonnelRoleCoverage>() : new List<PersonnelRoleCoverage>();
			var block = window?.Policy?.Qualification == RosterQualificationModes.Block;
			// Module states read three ways: on, confirmed off, or unknown. Unknown labor rules are still checked (a check that cannot run leaves
			// the member out); unknown availability proposes no fill or swap for any gap.
			var laborOn = await StateAsync(() => _labor.GetEnabledStateAsync(departmentId)) != false;
			var availabilityState = await StateAsync(() => _availability.GetEnabledStateAsync(departmentId));

			// A source day and group that is itself short never gives anyone up (nor does a day short shift-wide).
			var shortSources = new HashSet<(int, int)>(short_.Select(n => (n.ShiftDayId, n.GroupId ?? 0)));
			bool IsShort(int shiftDayId, int sourceGroupId) => shortSources.Contains((shiftDayId, sourceGroupId)) || shortSources.Contains((shiftDayId, 0));

			var vacancyFor = await OpenVacanciesAsync(departmentId, userId, needs, now, horizon);
			var windows = new Dictionary<(DateTime, DateTime), WindowFacts>();
			var qualification = new Dictionary<(string, int), int?>();
			var memberKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			var proposalIndex = 0;

			for (var gi = 0; gi < needs.Count; gi++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var need = needs[gi];
				var gap = new ScheduleGapDraft { Key = ScheduleAssistantRules.GapKey(gi), Need = need, VacancyId = vacancyFor.TryGetValue(gi, out var vacancyId) ? vacancyId : null };
				draft.Gaps.Add(gap);

				if (!windows.TryGetValue((need.StartsOnUtc, need.EndsOnUtc), out var facts))
					windows[(need.StartsOnUtc, need.EndsOnUtc)] = facts = await WindowFactsAsync(departmentId, need.StartsOnUtc, need.EndsOnUtc, availabilityState);
				var onDutyOverlapping = new HashSet<string>(onDutyAhead.Where(s => s.Overlaps(need.StartsOnUtc, need.EndsOnUtc)).Select(s => s.UserId), StringComparer.OrdinalIgnoreCase);
				var gapHours = Math.Round((need.EndsOnUtc - need.StartsOnUtc).TotalHours, 1);

				int? ViaRole(string member)
				{
					if (!need.RoleId.HasValue)
						return 0;
					var key = (member.ToUpperInvariant(), need.RoleId.Value);
					if (!qualification.TryGetValue(key, out var via))
						qualification[key] = via = QualifyingRole(departmentId, need.RoleId.Value, member, rolesByUser, coverages);
					return via;
				}

				// The group's segments on a source day: who else stays on, and when.
				List<RosterSegment> InGroup(int shiftDayId, int sourceGroupId) => ahead.Where(s => s.ShiftDayId == shiftDayId && s.GroupId == sourceGroupId).ToList();

				// The member's own segments on a source day in one group (a tour may be split, as by a partial trade).
				List<RosterSegment> Own(RosterSegment source) => ahead.Where(s => s.ShiftDayId == source.ShiftDayId && s.GroupId == source.GroupId &&
				                                                                 string.Equals(s.UserId, source.UserId, StringComparison.OrdinalIgnoreCase)).ToList();

				ScheduleProposal Proposal(ScheduleProposalKinds kind, string member, RosterSegment source, double extraHours) => new ScheduleProposal
				{
					Kind = kind,
					UserId = member,
					Name = names.TryGetValue(member, out var name) && !string.IsNullOrWhiteSpace(name) ? name : null,
					ShiftDayId = need.ShiftDayId,
					SourceShiftDayId = source?.ShiftDayId,
					SourceShiftId = source?.ShiftId,
					SourceGroupId = source?.GroupId,
					SourceStartsOnUtc = source?.StartsOnUtc,
					SourceEndsOnUtc = source?.EndsOnUtc,
					ExtraHours = Math.Max(0, Math.Round(extraHours, 1)),
					AvailableWholeWindow = facts.AvailableWhole.Contains(member),
					RecentHours = hours.TryGetValue(member, out var h) ? h : 0
				};

				// Move-ups: on duty for the whole gap on another day or (for a group role) another group, in a group whose required roles stay
				// covered without them for the whole gap. A tour covering only part of the gap is not a move-up: it would leave the rest uncovered.
				var moveUps = ahead
					.Where(s => s.GroupId.HasValue && activeSet.Contains(s.UserId) && s.Overlaps(need.StartsOnUtc, need.EndsOnUtc) &&
					            (s.ShiftDayId != need.ShiftDayId || (need.Kind == (int)ShiftCoverageAlertKinds.GroupRole && need.GroupId.HasValue && s.GroupId != need.GroupId)) &&
					            !IsShort(s.ShiftDayId.Value, s.GroupId.Value) && schedules.ContainsKey(s.ShiftDayId.Value))
					.GroupBy(s => s.UserId, StringComparer.OrdinalIgnoreCase)
					.Select(g => g.OrderBy(s => s.StartsOnUtc).FirstOrDefault(s => ScheduleAssistantRules.OnDutyThroughout(Own(s), need.StartsOnUtc, need.EndsOnUtc)))
					.Where(s => s != null && ViaRole(s.UserId).HasValue &&
					            ScheduleAssistantRules.CanSpareThroughout(schedules[s.ShiftDayId.Value], s.GroupId.Value, s.UserId,
						            InGroup(s.ShiftDayId.Value, s.GroupId.Value), rolesByUser, need.StartsOnUtc, need.EndsOnUtc))
					.Select(s => Proposal(ScheduleProposalKinds.MoveUp, s.UserId, s, 0)).ToList();
				var taken = new HashSet<string>(moveUps.Select(p => p.UserId), StringComparer.OrdinalIgnoreCase);

				// Swaps: free over the gap (not on duty, on leave or unavailable) and rostered on another day ahead whose group's required roles stay
				// covered without them for the whole of their tour there. Extra hours: the gap's length less the tour's.
				var swaps = !facts.Read ? new List<ScheduleProposal>() : ahead
					.Where(s => s.GroupId.HasValue && s.StartsOnUtc > now && s.ShiftDayId != need.ShiftDayId && !s.Overlaps(need.StartsOnUtc, need.EndsOnUtc) &&
					            activeSet.Contains(s.UserId) && !taken.Contains(s.UserId) && !onDutyOverlapping.Contains(s.UserId) &&
					            !facts.OnLeave.Contains(s.UserId) && !facts.Unavailable.Contains(s.UserId) &&
					            !IsShort(s.ShiftDayId.Value, s.GroupId.Value) && schedules.ContainsKey(s.ShiftDayId.Value))
					.GroupBy(s => s.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.OrderBy(s => s.StartsOnUtc).First())
					.Select(s => (Source: s, Tour: Own(s)))
					.Where(x => ViaRole(x.Source.UserId).HasValue &&
					            ScheduleAssistantRules.CanSpareThroughout(schedules[x.Source.ShiftDayId.Value], x.Source.GroupId.Value, x.Source.UserId,
						            InGroup(x.Source.ShiftDayId.Value, x.Source.GroupId.Value), rolesByUser, x.Tour.Min(t => t.StartsOnUtc), x.Tour.Max(t => t.EndsOnUtc)))
					.Select(x => Proposal(ScheduleProposalKinds.Swap, x.Source.UserId, x.Source, gapHours - TourHours(x.Tour))).ToList();
				foreach (var p in swaps)
					taken.Add(p.UserId);

				// Fills: active, off duty over the gap (static crews included), not on leave or unavailable, qualified for the seat's role.
				var fills = !facts.Read ? new List<ScheduleProposal>() : activeSet
					.Where(u => !taken.Contains(u) && !onDutyOverlapping.Contains(u) && !facts.OnLeave.Contains(u) && !facts.Unavailable.Contains(u) && ViaRole(u).HasValue)
					.Select(u => Proposal(ScheduleProposalKinds.Fill, u, null, gapHours)).ToList();

				var kept = new List<ScheduleProposal>();
				kept.AddRange(await CheckedAsync(departmentId, need, ScheduleAssistantRules.Order(moveUps), ScheduleAssistantRules.MaxMoveUpsPerGap,
					ScheduleAssistantRules.MaxMoveUpsPerGap * 2, laborOn, block, ViaRole, cancellationToken));
				kept.AddRange(await CheckedAsync(departmentId, need, ScheduleAssistantRules.Order(swaps), ScheduleAssistantRules.MaxSwapsPerGap,
					ScheduleAssistantRules.MaxSwapsPerGap * 2, laborOn, block, ViaRole, cancellationToken));
				kept.AddRange(await CheckedAsync(departmentId, need, ScheduleAssistantRules.Order(fills), ScheduleAssistantRules.MaxFillsPerGap,
					ScheduleAssistantRules.MaxFillChecksPerGap, laborOn, block, ViaRole, cancellationToken));

				foreach (var proposal in ScheduleAssistantRules.Order(kept))
				{
					if (!memberKeys.TryGetValue(proposal.UserId, out var memberKey))
						memberKeys[proposal.UserId] = memberKey = ScheduleAssistantRules.CandidateKey(memberKeys.Count);
					proposal.MemberKey = memberKey;
					proposal.Key = ScheduleAssistantRules.ProposalKey(proposalIndex++);
					gap.Proposals.Add(proposal);
				}
			}

			var all = draft.Gaps.SelectMany(g => g.Proposals).ToList();
			if (all.Count == 0)
			{
				draft.AiState = ScheduleAssistantAiStates.NothingToRank;
				return draft;
			}

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var roleNames = (lookAhead.RoleNames ?? new Dictionary<int, string>());
			var gapItems = draft.Gaps.Where(g => g.Proposals.Count > 0).Select(g => new AiAssistantItem(g.Key, GapFacts(g.Need, roleNames, department))).ToList();
			// The model ranks at most AiScheduleAssistantPrompt.MaxProposals (its answer must fit the client's tool-argument limit), shared evenly by
			// the gaps: each gap's first proposals in the deterministic order; the rest follow them unexplained.
			var perGap = Math.Max(1, AiScheduleAssistantPrompt.MaxProposals / Math.Max(1, gapItems.Count));
			var proposalItems = draft.Gaps.SelectMany(g => g.Proposals.Take(perGap)
				.Select(p => new AiAssistantItem(p.Key, ProposalFacts(p, department), g.Key))).ToList();
			var messages = AiScheduleAssistantPrompt.ScheduleMessages(gapItems, proposalItems, language);
			var (answer, state) = await AskAsync(departmentId, messages, AiScheduleAssistantPrompt.Tool(false, proposalItems.Count), result =>
			{
				using var document = AiScheduleAssistantPrompt.Parse(result, false);
				return AiScheduleAssistantPrompt.ValidateSchedule(document, gapItems, proposalItems);
			}, cancellationToken);

			draft.AiState = state;
			if (answer != null)
			{
				var keyNames = memberKeys.ToDictionary(p => p.Value, p => names.TryGetValue(p.Key, out var n) ? n : null, StringComparer.Ordinal);
				var reasons = answer.Order.GroupBy(o => o.Key).ToDictionary(g => g.Key, g => g.First().Reason, StringComparer.Ordinal);
				var order = answer.Order.Select(o => o.Key).ToList();
				foreach (var gap in draft.Gaps)
				{
					gap.Proposals = ScheduleAssistantRules.ApplyOrder(gap.Proposals, order, p => p.Key);
					foreach (var proposal in gap.Proposals)
						proposal.AiReason = reasons.TryGetValue(proposal.Key, out var reason) ? MapKeys(reason, keyNames) : null;
				}
				draft.DroppedKeys = answer.Dropped;
			}

			foreach (var gap in draft.Gaps)
				for (var i = 0; i < gap.Proposals.Count; i++)
					gap.Proposals[i].Rank = i + 1;
			return draft;
		}

		/// <summary>
		/// The first <paramref name="keep"/> proposals the labor rule check (Assign point; a swap or move-up replaces the source day) and, for a
		/// role seat, the certification evaluation allow, trying at most <paramref name="tries"/>. A Block or RequireReason finding leaves the
		/// member out (a person may still override on the page that applies it); a warning is flagged. A check that could not run leaves the
		/// member out too: an unchecked proposal is never presented as clean. Reads only.
		/// </summary>
		private async Task<List<ScheduleProposal>> CheckedAsync(int departmentId, ShiftCoverageNeed need, List<ScheduleProposal> ordered, int keep, int tries,
			bool laborOn, bool block, Func<string, int?> viaRole, CancellationToken cancellationToken)
		{
			var kept = new List<ScheduleProposal>();
			foreach (var proposal in ordered.Take(tries))
			{
				if (kept.Count >= keep)
					break;
				cancellationToken.ThrowIfCancellationRequested();

				if (laborOn)
				{
					var check = await LaborCheckAsync(new LaborRuleCheckInput
					{
						DepartmentId = departmentId,
						UserId = proposal.UserId,
						Point = LaborRulePoints.Assign,
						StartsOnUtc = need.StartsOnUtc,
						EndsOnUtc = need.EndsOnUtc,
						SubjectId = need.ShiftDayId.ToString(CultureInfo.InvariantCulture),
						ShiftDayId = need.ShiftDayId,
						ReplacesShiftDayId = proposal.SourceShiftDayId
					}, cancellationToken);
					if (check == null || check.CheckFailed || check.IsBlocked || check.NeedsReason)
						continue;
					proposal.LaborWarning = check.Findings?.Count > 0;
				}

				if (need.RoleId.HasValue)
				{
					var qualification = await CertificationAsync(departmentId, viaRole(proposal.UserId) is int via && via > 0 ? via : need.RoleId.Value, proposal.UserId, need.StartsOnUtc);
					if (qualification == SeatQualification.Unqualified && block)
						continue;
					proposal.CertificationWarning = qualification != SeatQualification.Qualified;
				}

				kept.Add(proposal);
			}

			return kept;
		}

		/// <summary>The role through which the member could sit in a seat needing <paramref name="roleId"/> (role coverage hierarchy); null when none.</summary>
		private static int? QualifyingRole(int departmentId, int roleId, string userId, IReadOnlyDictionary<string, HashSet<int>> rolesByUser,
			List<PersonnelRoleCoverage> coverages)
		{
			var roleIds = rolesByUser.TryGetValue(userId, out var roles) ? roles.ToList() : new List<int>();
			if (roleIds.Count == 0)
				return null;
			var seat = new ShiftPosition
			{
				DepartmentId = departmentId,
				RequiredRoleId = roleId,
				MinimumCount = 1,
				IsRequired = true,
				QualificationMode = (int)SeatQualificationModes.Warn
			};
			var assignment = ShiftPositionEvaluator.Evaluate(new[] { seat }, new[] { new SeatCandidate { UserId = userId, RoleIds = roleIds } }, coverages)
				.FirstOrDefault()?.Seats.FirstOrDefault();
			return assignment == null ? null : assignment.ViaRoleId ?? roleId;
		}

		private async Task<SeatQualification> CertificationAsync(int departmentId, int roleId, string userId, DateTime onDate)
		{
			try
			{
				var evaluation = await _certifications.EvaluateUserForRoleAsync(departmentId, roleId, userId, onDate);
				if (evaluation == null || (evaluation.Qualified && (evaluation.Violations == null || evaluation.Violations.Count == 0)))
					return SeatQualification.Qualified;
				return evaluation.Qualified || evaluation.WarningsOnly ? SeatQualification.Warning : SeatQualification.Unqualified;
			}
			catch (Exception ex)
			{
				// As the seat evaluator: a certification read that fails never leaves anyone out; it reads as a warning.
				Logging.LogException(ex, "Schedule assistant: a seat qualification could not be read.");
				return SeatQualification.Warning;
			}
		}

		private async Task<LaborRuleCheckResult> LaborCheckAsync(LaborRuleCheckInput input, CancellationToken cancellationToken)
		{
			try
			{
				return await _labor.CheckAsync(input, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				// A check that could not run is not a clean check: the caller leaves the member out of the draft.
				Logging.LogException(ex, "Schedule assistant: a labor rule check could not run.");
				return LaborRuleCheckResult.Failed;
			}
		}

		/// <summary>
		/// Leave and availability over one gap. A failed read is not a reason to propose someone: fills and swaps are left out for it, as they are
		/// when the availability module's state could not be read (<paramref name="availabilityState"/> null). Confirmed off: no windows to read.
		/// </summary>
		private async Task<WindowFacts> WindowFactsAsync(int departmentId, DateTime startsOnUtc, DateTime endsOnUtc, bool? availabilityState)
		{
			var facts = new WindowFacts();
			if (availabilityState == null)
				return facts;
			try
			{
				foreach (var period in await _leave.GetOffDutyOverlappingAsync(departmentId, startsOnUtc, endsOnUtc) ?? new List<MemberLeavePeriod>())
					if (period != null && !string.IsNullOrWhiteSpace(period.UserId))
						facts.OnLeave.Add(period.UserId);
				if (availabilityState == true)
				{
					foreach (var w in await _availability.GetWindowsAsync(departmentId, startsOnUtc, endsOnUtc) ?? new List<AvailabilityWindow>())
						if (w != null && w.Kind == (int)MemberAvailabilityKinds.Unavailable && w.StartsOnUtc < endsOnUtc && w.EndsOnUtc > startsOnUtc && !string.IsNullOrWhiteSpace(w.UserId))
							facts.Unavailable.Add(w.UserId);
					foreach (var w in await _availability.GetAvailableForAsync(departmentId, startsOnUtc, endsOnUtc) ?? new List<AvailabilityWindow>())
						if (w != null && !string.IsNullOrWhiteSpace(w.UserId))
							facts.AvailableWhole.Add(w.UserId);
				}
				facts.Read = true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Schedule assistant: leave or availability could not be read; no fill or swap is proposed for the gap.");
			}

			return facts;
		}

		/// <summary>The open vacancies already covering the gaps (gap index to vacancy id), when the member manages vacancies.</summary>
		private async Task<Dictionary<int, int>> OpenVacanciesAsync(int departmentId, string userId, List<ShiftCoverageNeed> needs, DateTime fromUtc, DateTime toUtc)
		{
			var result = new Dictionary<int, int>();
			try
			{
				if (!await _vacancies.IsEnabledAsync(departmentId))
					return result;
				var access = await _vacancies.GetAccessAsync(departmentId, userId);
				if (access == null || !access.CanManageAny)
					return result;
				var open = (await _vacancies.GetVacanciesAsync(departmentId, userId, new VacancyFilter { FromUtc = fromUtc, ToUtc = toUtc }) ?? new List<StaffingVacancy>())
					.Where(v => v != null && v.IsOpen && v.ShiftDayId.HasValue).ToList();
				for (var i = 0; i < needs.Count; i++)
				{
					var need = needs[i];
					var match = open.Where(v => v.ShiftDayId == need.ShiftDayId &&
					                            (need.ShiftPositionId.HasValue ? v.ShiftPositionId == need.ShiftPositionId
						                            : v.RoleId == need.RoleId && (!need.GroupId.HasValue || v.DepartmentGroupId == need.GroupId)))
						.OrderBy(v => v.StaffingVacancyId).FirstOrDefault();
					if (match != null)
						result[i] = match.StaffingVacancyId;
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Schedule assistant: open vacancies could not be read; the gaps link to their shift days only.");
			}

			return result;
		}

		/// <summary>What the model is told about a gap: when (department local), what it needs (kind and role label) and how short it is.</summary>
		public static string GapFacts(ShiftCoverageNeed need, IReadOnlyDictionary<int, string> roleNames, Department department)
		{
			var kind = need.Kind switch
			{
				(int)ShiftCoverageAlertKinds.GroupRole => "a group's required role",
				(int)ShiftCoverageAlertKinds.Position => "a required position",
				_ => "a minimum complement seat"
			};
			var role = need.RoleId.HasValue && roleNames != null && roleNames.TryGetValue(need.RoleId.Value, out var name) && !string.IsNullOrWhiteSpace(name)
				? Cap(name.Trim(), 60) : need.RoleId.HasValue ? "a role" : "any role";
			return "starts: " + Local(need.StartsOnUtc, department) + "; ends: " + Local(need.EndsOnUtc, department) + " (department local time)" +
			       "; short of: " + kind + " (" + role + "); short by: " + need.Shortfall.ToString(CultureInfo.InvariantCulture) +
			       "; required: " + need.Required.ToString(CultureInfo.InvariantCulture) + "; filled: " + need.Filled.ToString(CultureInfo.InvariantCulture);
		}

		/// <summary>
		/// One proposal's facts: its kind, the member's anonymous key, the extra hours it adds (<see cref="ScheduleProposal.ExtraHours"/>: none for a
		/// move-up, the gap less the source tour for a swap, the gap for a fill), the checks' flags and hours. Never a name or id.
		/// </summary>
		public static string ProposalFacts(ScheduleProposal p, Department department)
		{
			var extra = "; extra hours: " + (p.ExtraHours > 0 ? Hours(p.ExtraHours) : "no");
			var what = p.Kind switch
			{
				ScheduleProposalKinds.MoveUp => "move-up of member " + p.MemberKey + ": on duty for the whole gap on another shift or group whose required roles stay covered without them" + extra,
				ScheduleProposalKinds.Swap => "swap for member " + p.MemberKey + ": works this gap instead of their tour starting " + Local(p.SourceStartsOnUtc ?? default, department) +
				                              ", whose group's required roles stay covered without them" + extra,
				_ => "fill by member " + p.MemberKey + ": off duty over the gap" + extra
			};
			return what + "; available for the whole window: " + YesNo(p.AvailableWholeWindow) + "; labor rule warning: " + YesNo(p.LaborWarning) +
			       "; certification warning: " + YesNo(p.CertificationWarning) +
			       "; hours on duty in the last " + ScheduleAssistantRules.HoursLookBackDays.ToString(CultureInfo.InvariantCulture) + " days: " + Hours(p.RecentHours);
		}

		#endregion Schedule assistant

		#region Model call

		/// <summary>
		/// One metered exchange: the operator's model must be configured, the department's monthly budget must hold the reservation, and an
		/// inference slot must come free within <see cref="AdmissionWaitSeconds"/>. The answer is validated inside the meter so the ledger records
		/// Answered or InvalidOutput; failed inference is not charged. Returns the validated answer, or null with the reason.
		/// </summary>
		private async Task<(T Answer, ScheduleAssistantAiStates State)> AskAsync<T>(int departmentId, IReadOnlyList<LlmMessage> messages, LlmTool tool,
			Func<LlmResult, T> validate, CancellationToken cancellationToken) where T : class
		{
			if (!OperatorConfigured())
				return (null, ScheduleAssistantAiStates.Unconfigured);

			AiUsageReservation reservation;
			try
			{
				var (held, refused) = await ReserveAsync(departmentId, cancellationToken);
				if (held == null)
					return (null, refused);
				reservation = held;
			}
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				// A client that went away mid-read is a cancellation, not a budget failure (a cancelled command may surface as a provider error).
				cancellationToken.ThrowIfCancellationRequested();
				Logging.LogException(ex, $"Schedule assistant: the Enhanced AI budget could not be read for department {departmentId}.");
				return (null, ScheduleAssistantAiStates.Unavailable);
			}

			var used = 0;
			var ledger = "Unavailable";
			try
			{
				LlmResult result;
				using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
				{
					deadline.CancelAfter(RequestTimeout);
					try
					{
						result = await _client.Value.CompleteAsync(new LlmRequest(AiConfig.Model, messages, new[] { tool }, MaxOutputTokens,
							AiCacheIsolation.SaltFor(departmentId, AiConfig.SendCacheSalt, AiConfig.CacheSaltKey, AiConfig.AuditHmacKey)), deadline.Token);
					}
					catch (Exception ex) when (ex is LlmUnavailableException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
					{
						return (null, ScheduleAssistantAiStates.Unavailable);
					}
				}

				if (result == null)
					return (null, ScheduleAssistantAiStates.Unavailable);
				used = Math.Min(reservation.Tokens, Math.Max(0, result.InputTokens + result.OutputTokens));
				try
				{
					var answer = validate(result);
					ledger = "Answered";
					return (answer, ScheduleAssistantAiStates.Drafted);
				}
				catch (Exception ex) when (ex is ArgumentException || ex is JsonException)
				{
					ledger = "InvalidOutput";
					return (null, ScheduleAssistantAiStates.InvalidOutput);
				}
			}
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				Logging.LogException(ex, $"Schedule assistant: the model call failed for department {departmentId}.");
				return (null, ScheduleAssistantAiStates.Unavailable);
			}
			finally
			{
				// Apart from the request: a client that went away does not abandon the ledger write.
				await SettleAsync(reservation, used, ledger);
			}
		}

		/// <summary>
		/// Completes the reservation with the tokens the exchange used (the actual count for an answered or invalid answer, none when the model did
		/// not answer). The completion only updates an open reservation, so it is retried a few times within <see cref="SettleTimeout"/>, on its
		/// own deadline. When every attempt fails the reservation stays charged at its full size for the month, as for every other Enhanced AI
		/// feature (its admission slot frees when it expires); the failure is logged.
		/// </summary>
		private async Task SettleAsync(AiUsageReservation reservation, int used, string ledger)
		{
			using var settle = new CancellationTokenSource(SettleTimeout, _clock);
			for (var attempt = 1; ; attempt++)
			{
				try
				{
					await _usage.CompleteAsync(reservation, used, ledger, settle.Token);
					return;
				}
				catch (Exception ex) when (attempt < SettleAttempts && !settle.IsCancellationRequested)
				{
					Logging.LogDebug($"Schedule assistant: usage completion attempt {attempt} failed ({ex.GetType().Name}); retrying.");
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Schedule assistant: usage could not be completed for reservation {reservation?.Id}; it stays charged at {reservation?.Tokens} tokens.");
					return;
				}

				try { await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), _clock, settle.Token); }
				catch (OperationCanceledException)
				{
					Logging.LogError($"Schedule assistant: usage completion for reservation {reservation?.Id} ran out of time; it stays charged at {reservation?.Tokens} tokens.");
					return;
				}
			}
		}

		/// <summary>
		/// The department's budget must hold the reservation; then a shared inference slot, waited for briefly. The whole admission (budget read,
		/// admission transaction, waits) is bounded by <see cref="AdmissionWaitSeconds"/>: a reservation that commits after that is completed
		/// unused and the draft answers Busy, rather than start the model's own window late. A slot free at once is taken at once.
		/// </summary>
		private async Task<(AiUsageReservation Reservation, ScheduleAssistantAiStates Refused)> ReserveAsync(int departmentId, CancellationToken cancellationToken)
		{
			var tier = AiOperatorSettings.IsListedDepartment(AiConfig.SelfHostedDepartmentIds, departmentId) ? AdminAssistAskTiers.SelfHosted : AdminAssistAskTiers.EnhancedAi;
			var giveUp = UtcNow.AddSeconds(AdmissionWaitSeconds);
			using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(AdmissionWaitSeconds), _clock);
			using var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
			try
			{
				while (true)
				{
					var now = UtcNow;
					if (await _usage.RemainingAsync(departmentId, now, AiConfig.MonthlyTokenLimit, admission.Token) < ReservedTokens)
						return (null, ScheduleAssistantAiStates.BudgetExhausted);
					var reservation = await _admission.ReserveBackgroundAsync(departmentId, ScheduleAssistantRules.Feature, tier, now, ReservedTokens, AiConfig.MonthlyTokenLimit,
						admission.Token);
					if (reservation != null)
					{
						if (UtcNow <= giveUp)
							return (reservation, ScheduleAssistantAiStates.Drafted);
						// Admitted too late (a slow budget read or a contended admission lock): give the slot back unused.
						await SettleAsync(reservation, 0, "Cancelled");
						return (null, ScheduleAssistantAiStates.Busy);
					}
					if (UtcNow >= giveUp)
						return (null, ScheduleAssistantAiStates.Busy);
					await Task.Delay(TimeSpan.FromMilliseconds(500), _clock, admission.Token);
				}
			}
			catch (Exception) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
			{
				// The admission deadline stopped a read or the admission transaction (a cancelled command may surface as a provider error).
				return (null, ScheduleAssistantAiStates.Busy);
			}
		}

		#endregion Model call

		#region Helpers

		/// <summary>Hours on duty per member over the look-back; null when the roster could not be read (then no hours are shown or sent).</summary>
		private async Task<Dictionary<string, double>> RecentHoursAsync(int departmentId, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var from = nowUtc.AddDays(-ScheduleAssistantRules.HoursLookBackDays);
			try
			{
				var window = await _roster.ResolveAsync(departmentId, from, nowUtc, new RosterResolveOptions { NowUtc = nowUtc }, cancellationToken);
				return ScheduleAssistantRules.HoursOnDuty(window?.Segments, from, nowUtc);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Schedule assistant: hours on duty could not be read.");
				return null;
			}
		}

		/// <summary>Member keys in a validated reason become the members' names (local only); a reason naming a key without a name is dropped.</summary>
		public static string MapKeys(string reason, IReadOnlyDictionary<string, string> names)
		{
			if (string.IsNullOrWhiteSpace(reason))
				return null;
			var ok = true;
			var mapped = MemberKeys.Replace(reason, m =>
			{
				if (names != null && names.TryGetValue(m.Value, out var name) && !string.IsNullOrWhiteSpace(name))
					return name.Trim();
				ok = false;
				return m.Value;
			});
			return ok ? mapped : null;
		}

		/// <summary>A module's state: true on, false confirmed off, null when it could not be read (a read that throws is unknown too).</summary>
		private static async Task<bool?> StateAsync(Func<Task<bool?>> read)
		{
			try
			{
				return await read();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Schedule assistant: a module switch could not be read.");
				return null;
			}
		}

		/// <summary>The hours of one member's tour (its segments, overlaps counted once).</summary>
		private static double TourHours(List<RosterSegment> tour) =>
			tour == null || tour.Count == 0 ? 0
				: ScheduleAssistantRules.HoursOnDuty(tour, tour.Min(t => t.StartsOnUtc), tour.Max(t => t.EndsOnUtc)).Values.FirstOrDefault();

		private static string Local(DateTime utc, Department department)
		{
			if (utc == default)
				return "unknown";
			var local = department == null ? DateTime.SpecifyKind(utc, DateTimeKind.Utc) : DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department);
			return local.ToString("ddd yyyy-MM-dd ", CultureInfo.InvariantCulture) +
			       local.ToString(department?.Use24HourTime == true ? "HH:mm" : "h:mm tt", CultureInfo.InvariantCulture);
		}

		private static string YesNo(bool value) => value ? "yes" : "no";

		private static string Hours(double? value) => value.HasValue ? value.Value.ToString("0.#", CultureInfo.InvariantCulture) : "unknown";

		private static string Cap(string value, int max) => string.IsNullOrEmpty(value) ? value : value.Length <= max ? value : value.Substring(0, max);

		#endregion Helpers
	}
}

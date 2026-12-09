using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;

namespace Resgrid.Model.ShiftPacks
{
	// Shifts SM9 AI (Enhanced AI, VS29): the callback and schedule assistant. Advisory only: it drafts a shortlist or a list of proposals a
	// person reviews and applies through the existing pages; it never writes a schedule, vacancy, offer or campaign. Eligibility comes from the
	// existing deterministic services; the model (when it may run) only orders and explains among the candidates it is shown, by anonymous key.

	/// <summary>Why a draft could not be made at all (the panel shows the refusal; nothing else happens).</summary>
	public enum ScheduleAssistantErrors
	{
		None = 0,
		/// <summary>The Ai.ScheduleAssistant flag, Ai.Enhanced or the Enhanced AI add-on is missing (the panel is hidden; routes 404).</summary>
		NotEntitled = 1,
		/// <summary>The member lacks the right the underlying page needs (Manage Vacancies for callbacks; the coverage scope for the schedule).</summary>
		NotAllowed = 2,
		NotFound = 3,
		/// <summary>The vacancy is no longer open, or it starts too soon to offer.</summary>
		NotOpen = 4,
		/// <summary>A callback is already running for the vacancy (its offers are the shortlist now).</summary>
		CampaignRunning = 5,
		/// <summary>The roster could not be read: nothing is proposed from a read that did not happen (SF-13).</summary>
		RosterUnavailable = 6,
		/// <summary>The Shifts module, Shifts.Vacancies or Shifts.Coverage is off.</summary>
		Disabled = 7
	}

	/// <summary>Whether the model's draft was used; every state but <see cref="Drafted"/> shows the deterministic order with an "AI unavailable" note.</summary>
	public enum ScheduleAssistantAiStates
	{
		Drafted = 0,
		/// <summary>The operator's model is not configured (endpoint, key, reviewed and pinned model).</summary>
		Unconfigured = 1,
		/// <summary>The department's monthly Enhanced AI token budget is used up.</summary>
		BudgetExhausted = 2,
		/// <summary>No inference slot came free in time.</summary>
		Busy = 3,
		/// <summary>The model did not answer (down, timed out).</summary>
		Unavailable = 4,
		/// <summary>The answer failed validation (no shown key, malformed output): it was discarded.</summary>
		InvalidOutput = 5,
		/// <summary>Nothing to order (no candidate or no proposal): the model was not asked.</summary>
		NothingToRank = 6
	}

	/// <summary>One eligible member on the callback shortlist (every member here passed the campaign's own checks).</summary>
	public sealed class CallbackAssistantCandidate
	{
		/// <summary>The anonymous key the model saw ("C1"); never a name or user id.</summary>
		public string Key { get; set; }

		public string UserId { get; set; }

		/// <summary>Display name (local only; never sent to the model).</summary>
		public string Name { get; set; }

		/// <summary>1-based place in the draft order.</summary>
		public int Rank { get; set; }

		/// <summary>1-based place in the free campaign order (the deterministic order).</summary>
		public int CampaignPosition { get; set; }

		public bool AvailableWholeWindow { get; set; }

		public bool InVacancyGroup { get; set; }

		/// <summary>A labor rule warns at the Offer point (offered anyway; blocking rules already skipped the member).</summary>
		public bool LaborWarning { get; set; }

		/// <summary>Hours on duty (confirmed roster segments) in the last <see cref="ScheduleAssistantRules.HoursLookBackDays"/> days; null when the roster could not be read.</summary>
		public double? RecentHours { get; set; }

		/// <summary>The model's one-line reason (keys mapped back to names); null when the model was not used or its reason failed validation.</summary>
		public string AiReason { get; set; }
	}

	/// <summary>The callback assistant's draft for one open vacancy.</summary>
	public sealed class CallbackAssistantDraft
	{
		public ScheduleAssistantErrors Error { get; set; }

		public int StaffingVacancyId { get; set; }

		public StaffingVacancy Vacancy { get; set; }

		public ScheduleAssistantAiStates AiState { get; set; } = ScheduleAssistantAiStates.Unavailable;

		public bool AiUsed => AiState == ScheduleAssistantAiStates.Drafted;

		/// <summary>The shortlist, best first (at most <see cref="ScheduleAssistantRules.MaxCallbackCandidates"/>).</summary>
		public List<CallbackAssistantCandidate> Shortlist { get; set; } = new List<CallbackAssistantCandidate>();

		/// <summary>Every member the campaign would offer the seat to (the shortlist is its head).</summary>
		public int EligibleCount { get; set; }

		/// <summary>Members the campaign's checks left out (qualification, leave, roster, availability, channels, labor rules).</summary>
		public int SkippedCount { get; set; }

		/// <summary>Keys the model returned that it was never shown (dropped).</summary>
		public int DroppedKeys { get; set; }

		public DateTime GeneratedOnUtc { get; set; }

		public static CallbackAssistantDraft Fail(ScheduleAssistantErrors error, int staffingVacancyId = 0) =>
			new CallbackAssistantDraft { Error = error, StaffingVacancyId = staffingVacancyId };
	}

	/// <summary>What a schedule proposal does. The order is the deterministic preference: no extra hours first.</summary>
	public enum ScheduleProposalKinds
	{
		/// <summary>A member on duty at the same time whose own group stays covered moves to the short seat.</summary>
		MoveUp = 0,
		/// <summary>A member works the short day instead of another of their days ahead, whose group stays covered without them.</summary>
		Swap = 1,
		/// <summary>An eligible off-duty member works the short seat (a fill by hand or a callback).</summary>
		Fill = 2
	}

	/// <summary>One proposal for one coverage gap. A person applies it on the page it links to.</summary>
	public sealed class ScheduleProposal
	{
		/// <summary>The anonymous proposal key the model saw ("P1").</summary>
		public string Key { get; set; }

		/// <summary>The member's anonymous key ("C1"), one per member across the draft.</summary>
		public string MemberKey { get; set; }

		public ScheduleProposalKinds Kind { get; set; }

		public string UserId { get; set; }

		/// <summary>Display name (local only).</summary>
		public string Name { get; set; }

		/// <summary>The short shift day.</summary>
		public int ShiftDayId { get; set; }

		/// <summary>Move-up and swap: the shift day the member leaves.</summary>
		public int? SourceShiftDayId { get; set; }

		public int? SourceShiftId { get; set; }

		public int? SourceGroupId { get; set; }

		public DateTime? SourceStartsOnUtc { get; set; }

		public DateTime? SourceEndsOnUtc { get; set; }

		/// <summary>
		/// Hours the member works beyond what they are rostered for: none for a move-up (on duty for the whole gap), the gap's length less the
		/// source tour's for a swap (never below zero), the gap's length for a fill.
		/// </summary>
		public double ExtraHours { get; set; }

		public bool AvailableWholeWindow { get; set; }

		public bool LaborWarning { get; set; }

		/// <summary>A certification for the seat's role is missing or lapsed (Warn mode; Block mode leaves the member out).</summary>
		public bool CertificationWarning { get; set; }

		public double? RecentHours { get; set; }

		/// <summary>1-based place within its gap in the draft order.</summary>
		public int Rank { get; set; }

		public string AiReason { get; set; }
	}

	/// <summary>One short need of the look-ahead with its proposals.</summary>
	public sealed class ScheduleGapDraft
	{
		/// <summary>The anonymous gap key the model saw ("G1").</summary>
		public string Key { get; set; }

		public ShiftCoverageNeed Need { get; set; }

		/// <summary>An open vacancy already covering this seat (when the member manages vacancies): its callback page is the way to fill it.</summary>
		public int? VacancyId { get; set; }

		public List<ScheduleProposal> Proposals { get; set; } = new List<ScheduleProposal>();
	}

	/// <summary>The schedule assistant's draft for the coverage look-ahead.</summary>
	public sealed class ScheduleAssistantDraft
	{
		public ScheduleAssistantErrors Error { get; set; }

		public ScheduleAssistantAiStates AiState { get; set; } = ScheduleAssistantAiStates.Unavailable;

		public bool AiUsed => AiState == ScheduleAssistantAiStates.Drafted;

		public DateTime FromLocal { get; set; }

		public DateTime ToLocal { get; set; }

		/// <summary>The gaps considered, soonest first (at most <see cref="ScheduleAssistantRules.MaxGaps"/>).</summary>
		public List<ScheduleGapDraft> Gaps { get; set; } = new List<ScheduleGapDraft>();

		/// <summary>Every short need the look-ahead found (the draft covers the first ones).</summary>
		public int GapsFound { get; set; }

		public int DroppedKeys { get; set; }

		public DateTime GeneratedOnUtc { get; set; }

		/// <summary>Names for the source days' shifts and groups (the look-ahead's lookups plus the roster's).</summary>
		public Dictionary<int, string> ShiftNames { get; set; } = new Dictionary<int, string>();

		public Dictionary<int, string> GroupNames { get; set; } = new Dictionary<int, string>();

		public static ScheduleAssistantDraft Fail(ScheduleAssistantErrors error) => new ScheduleAssistantDraft { Error = error };
	}

	/// <summary>The assistant's pure rules: bounds, hours worked, whether a group can spare a member, and how the model's order is applied.</summary>
	public static class ScheduleAssistantRules
	{
		/// <summary>AiUsageLedger feature name.</summary>
		public const string Feature = "ScheduleAssistant";

		public const int MaxCallbackCandidates = 15;
		public const int MaxGaps = 8;
		public const int MaxFillsPerGap = 4;
		public const int MaxMoveUpsPerGap = 2;
		public const int MaxSwapsPerGap = 2;
		/// <summary>Fill candidates labor-checked per gap (the first ones in order) to find <see cref="MaxFillsPerGap"/> the rules allow.</summary>
		public const int MaxFillChecksPerGap = 8;
		public const int HoursLookBackDays = 14;
		public const int DefaultDays = 14;
		public const int MaxDays = 28;

		public static int ClampDays(int? days) => Math.Max(1, Math.Min(days ?? DefaultDays, MaxDays));

		public static string CandidateKey(int index) => "C" + (index + 1).ToString(CultureInfo.InvariantCulture);

		public static string ProposalKey(int index) => "P" + (index + 1).ToString(CultureInfo.InvariantCulture);

		public static string GapKey(int index) => "G" + (index + 1).ToString(CultureInfo.InvariantCulture);

		/// <summary>Hours on duty per member inside [fromUtc, toUtc) from confirmed roster segments (overlapping segments of one member count once).</summary>
		public static Dictionary<string, double> HoursOnDuty(IEnumerable<RosterSegment> segments, DateTime fromUtc, DateTime toUtc)
		{
			var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
			foreach (var member in (segments ?? Enumerable.Empty<RosterSegment>())
				         .Where(s => s != null && s.IsOnDuty && !string.IsNullOrWhiteSpace(s.UserId) && s.Overlaps(fromUtc, toUtc))
				         .GroupBy(s => s.UserId, StringComparer.OrdinalIgnoreCase))
			{
				var total = TimeSpan.Zero;
				DateTime? coveredTo = null;
				foreach (var segment in member.OrderBy(s => s.StartsOnUtc))
				{
					var start = segment.StartsOnUtc < fromUtc ? fromUtc : segment.StartsOnUtc;
					var end = segment.EndsOnUtc > toUtc ? toUtc : segment.EndsOnUtc;
					if (coveredTo.HasValue && start < coveredTo.Value)
						start = coveredTo.Value;
					if (end > start)
					{
						total += end - start;
						coveredTo = end;
					}
				}

				result[member.Key] = Math.Round(total.TotalHours, 1);
			}

			return result;
		}

		/// <summary>
		/// The member can leave their group on <paramref name="schedule"/> and every role the shift requires of that group stays covered by the
		/// others on duty in it (direct roles only, so the count never overstates cover). A group with no role requirement on record is never
		/// treated as able to spare anyone: the assistant cannot tell it would stay covered.
		/// </summary>
		public static bool CanSpare(ShiftDaySchedule schedule, int groupId, string userId, IEnumerable<string> othersOnDutyInGroup,
			IReadOnlyDictionary<string, HashSet<int>> rolesByUser)
		{
			var shiftGroup = (schedule?.Shift?.Groups ?? new List<ShiftGroup>()).FirstOrDefault(g => g != null && g.DepartmentGroupId == groupId);
			var required = (shiftGroup?.Roles ?? new List<ShiftGroupRole>()).Where(r => r != null && r.Required > 0).ToList();
			if (required.Count == 0)
				return false;

			var others = (othersOnDutyInGroup ?? Enumerable.Empty<string>())
				.Where(u => !string.IsNullOrWhiteSpace(u) && !string.Equals(u, userId, StringComparison.OrdinalIgnoreCase))
				.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			foreach (var role in required.GroupBy(r => r.PersonnelRoleId))
			{
				var needed = role.Sum(r => r.Required);
				var held = others.Count(u => rolesByUser != null && rolesByUser.TryGetValue(u, out var roles) && roles != null && roles.Contains(role.Key));
				if (held < needed)
					return false;
			}

			return true;
		}

		/// <summary>
		/// <see cref="CanSpare"/> at every moment of [<paramref name="fromUtc"/>, <paramref name="toUtc"/>): the group's other members on duty
		/// (<paramref name="groupSegments"/>, the source day's segments for the group) cover each required role throughout the window, not merely
		/// at some point of it. A member who leaves before the window ends, or comes on after it starts, covers only the stretch they are on.
		/// </summary>
		public static bool CanSpareThroughout(ShiftDaySchedule schedule, int groupId, string userId, IEnumerable<RosterSegment> groupSegments,
			IReadOnlyDictionary<string, HashSet<int>> rolesByUser, DateTime fromUtc, DateTime toUtc)
		{
			var others = (groupSegments ?? Enumerable.Empty<RosterSegment>())
				.Where(s => s != null && s.IsOnDuty && !string.IsNullOrWhiteSpace(s.UserId) && !string.Equals(s.UserId, userId, StringComparison.OrdinalIgnoreCase) &&
				            s.Overlaps(fromUtc, toUtc))
				.ToList();
			if (toUtc <= fromUtc)
				return CanSpare(schedule, groupId, userId, others.Select(s => s.UserId), rolesByUser);

			// Elementary stretches between every start and end inside the window: within one, who is on duty does not change.
			var cuts = new SortedSet<DateTime> { fromUtc, toUtc };
			foreach (var segment in others)
			{
				if (segment.StartsOnUtc > fromUtc && segment.StartsOnUtc < toUtc)
					cuts.Add(segment.StartsOnUtc);
				if (segment.EndsOnUtc > fromUtc && segment.EndsOnUtc < toUtc)
					cuts.Add(segment.EndsOnUtc);
			}

			var points = cuts.ToList();
			for (var i = 0; i < points.Count - 1; i++)
			{
				var (stretchStart, stretchEnd) = (points[i], points[i + 1]);
				if (!CanSpare(schedule, groupId, userId, others.Where(s => s.StartsOnUtc <= stretchStart && s.EndsOnUtc >= stretchEnd).Select(s => s.UserId), rolesByUser))
					return false;
			}

			return true;
		}

		/// <summary>True when the on-duty segments leave no moment of [<paramref name="fromUtc"/>, <paramref name="toUtc"/>) uncovered (back-to-back segments join).</summary>
		public static bool OnDutyThroughout(IEnumerable<RosterSegment> segments, DateTime fromUtc, DateTime toUtc)
		{
			var coveredTo = fromUtc;
			foreach (var segment in (segments ?? Enumerable.Empty<RosterSegment>())
				         .Where(s => s != null && s.IsOnDuty && s.Overlaps(fromUtc, toUtc)).OrderBy(s => s.StartsOnUtc))
			{
				if (segment.StartsOnUtc > coveredTo)
					return false;
				if (segment.EndsOnUtc > coveredTo)
					coveredTo = segment.EndsOnUtc;
				if (coveredTo >= toUtc)
					return true;
			}

			return coveredTo >= toUtc;
		}

		/// <summary>
		/// The model's order applied to a deterministic list: the items the model named (known keys, first mention) in its order, then every
		/// item it left out in the deterministic order. Unknown keys are ignored (the caller counts them as dropped).
		/// </summary>
		public static List<T> ApplyOrder<T>(IReadOnlyList<T> deterministic, IEnumerable<string> modelKeys, Func<T, string> keyOf)
		{
			var items = (deterministic ?? Array.Empty<T>()).ToList();
			var byKey = new Dictionary<string, T>(StringComparer.Ordinal);
			foreach (var item in items)
			{
				var key = keyOf(item);
				if (!string.IsNullOrEmpty(key))
					byKey.TryAdd(key, item);
			}

			var result = new List<T>();
			var taken = new HashSet<string>(StringComparer.Ordinal);
			foreach (var key in modelKeys ?? Enumerable.Empty<string>())
				if (key != null && byKey.TryGetValue(key, out var item) && taken.Add(key))
					result.Add(item);
			foreach (var item in items)
			{
				var key = keyOf(item);
				if (string.IsNullOrEmpty(key) || taken.Add(key))
					result.Add(item);
			}

			return result;
		}

		/// <summary>The deterministic order of one gap's proposals: move-ups, then swaps, then fills; within a kind fewer extra hours, then the member
		/// available for the whole window, without a labor or certification warning, with fewer recent hours first, then by name and id.</summary>
		public static List<ScheduleProposal> Order(IEnumerable<ScheduleProposal> proposals) =>
			(proposals ?? Enumerable.Empty<ScheduleProposal>()).Where(p => p != null)
				.OrderBy(p => (int)p.Kind)
				.ThenBy(p => p.ExtraHours)
				.ThenByDescending(p => p.AvailableWholeWindow)
				.ThenBy(p => p.LaborWarning)
				.ThenBy(p => p.CertificationWarning)
				.ThenBy(p => p.RecentHours ?? double.MaxValue)
				.ThenBy(p => (p.Name ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
				.ThenBy(p => p.UserId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
				.ToList();
	}
}

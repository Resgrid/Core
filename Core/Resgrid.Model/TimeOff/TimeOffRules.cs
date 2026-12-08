using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.Helpers;

namespace Resgrid.Model
{
	/// <summary>A request's dates: whole department-local days, or hours within one local day. UTC, end exclusive.</summary>
	public sealed class TimeOffWindow
	{
		public DateTime StartsOnUtc { get; set; }

		/// <summary>Exclusive: the start of the local day after the last day, or the end of the partial hours.</summary>
		public DateTime EndsOnUtc { get; set; }

		public bool IsPartial { get; set; }

		/// <summary>The first department-local date.</summary>
		public DateTime FirstLocalDate { get; set; }

		/// <summary>The last department-local date (inclusive).</summary>
		public DateTime LastLocalDate { get; set; }

		public int Days => (int)(LastLocalDate.Date - FirstLocalDate.Date).TotalDays + 1;

		public decimal LengthHours => Math.Round((decimal)(EndsOnUtc - StartsOnUtc).TotalHours, 2);

		public IEnumerable<DateTime> LocalDates()
		{
			for (var day = FirstLocalDate.Date; day <= LastLocalDate.Date; day = day.AddDays(1))
				yield return day;
		}
	}

	/// <summary>What a submission is checked against (all loaded by the service; the rules are pure).</summary>
	public sealed class TimeOffSubmitCheck
	{
		public TimeOffType Type { get; set; }
		public TimeOffPolicy Policy { get; set; }
		public IReadOnlyList<TimeOffBlackout> Blackouts { get; set; }
		public TimeOffWindow Window { get; set; }
		public DateTime NowUtc { get; set; }
		public DateTime TodayLocal { get; set; }
		public string Reason { get; set; }

		/// <summary>The member's pending and approved requests (the one being edited excluded).</summary>
		public IReadOnlyList<TimeOffRequest> MemberLiveRequests { get; set; }

		/// <summary>A supervisor records it for the member (a sick call): notice, advance and blackout do not apply.</summary>
		public bool RecordedBySupervisor { get; set; }
	}

	/// <summary>The person acting on a request, resolved by the service (group admin of, roles, Approve Time Off).</summary>
	public sealed class TimeOffActor
	{
		public string UserId { get; set; }
		public bool IsDepartmentAdmin { get; set; }

		/// <summary>The actor's own group.</summary>
		public int? GroupId { get; set; }

		/// <summary>Groups the actor is an admin of.</summary>
		public HashSet<int> AdminOfGroupIds { get; set; } = new HashSet<int>();

		public HashSet<int> RoleIds { get; set; } = new HashSet<int>();

		/// <summary>Holds PermissionTypes.ApproveTimeOff (142).</summary>
		public bool HoldsApproveTimeOff { get; set; }

		/// <summary>The 142 row is locked to group: the holder acts only on members of their own group.</summary>
		public bool ApproveTimeOffLockedToGroup { get; set; }
	}

	/// <summary>How an actor may decide a request.</summary>
	public enum TimeOffDecideRights
	{
		/// <summary>May not decide.</summary>
		None = 0,

		/// <summary>An approver of the member's policy (Supervisors mode).</summary>
		InPolicy = 1,

		/// <summary>Outside the approver chain: an Approve Time Off holder, or a department admin deciding their own request. Audited.</summary>
		OutsideChain = 2
	}

	/// <summary>
	/// Shifts SM4 time-off rules (shifts plan §4.7, §12.4, D14, D45). Pure: the service loads everything and every page, API and the sweep
	/// decide through here.
	/// </summary>
	public static class TimeOffRules
	{
		/// <summary>The longest request when the policy sets none.</summary>
		public const int MaxRequestDaysCap = 366;

		/// <summary>How far back a request may start, for types that need no notice (a sick day recorded the day after).</summary>
		public const int MaxRetroDays = 14;

		/// <summary>The most days the employees-off view and the calendar read at once.</summary>
		public const int MaxRangeDays = 93;

		/// <summary>The earliest department-local date a page or the API accepts.</summary>
		public static readonly DateTime EarliestLocalDate = new DateTime(1900, 1, 1);

		/// <summary>
		/// The latest department-local date a page or the API accepts: a year short of <see cref="DateTime.MaxValue"/>, so the end-exclusive
		/// next day, the default windows (two weeks, a year ahead) and the time-zone shift to UTC never overflow.
		/// </summary>
		public static readonly DateTime LatestLocalDate = new DateTime(9998, 12, 31);

		/// <summary>Whether <paramref name="localDate"/> is within <see cref="EarliestLocalDate"/>..<see cref="LatestLocalDate"/>.</summary>
		public static bool IsSupportedLocalDate(DateTime localDate) => localDate.Date >= EarliestLocalDate && localDate.Date <= LatestLocalDate;

		/// <summary>Whole local days <paramref name="firstLocalDate"/>..<paramref name="lastLocalDate"/>; null when the range is backwards.</summary>
		public static TimeOffWindow WholeDays(DateTime firstLocalDate, DateTime lastLocalDate, Department department)
		{
			if (department == null || lastLocalDate.Date < firstLocalDate.Date)
				return null;

			return new TimeOffWindow
			{
				FirstLocalDate = firstLocalDate.Date,
				LastLocalDate = lastLocalDate.Date,
				StartsOnUtc = TrainingDueDates.StartOfLocalDayUtc(firstLocalDate.Date, department),
				EndsOnUtc = TrainingDueDates.StartOfLocalDayUtc(lastLocalDate.Date.AddDays(1), department),
				IsPartial = false
			};
		}

		/// <summary>Hours <paramref name="from"/>..<paramref name="to"/> of one local day; null unless 0 &lt;= from &lt; to &lt;= 24h.</summary>
		public static TimeOffWindow Partial(DateTime localDate, TimeSpan from, TimeSpan to, Department department)
		{
			if (department == null || from < TimeSpan.Zero || to > TimeSpan.FromDays(1) || to <= from)
				return null;

			var day = DateTime.SpecifyKind(localDate.Date, DateTimeKind.Unspecified);
			return new TimeOffWindow
			{
				FirstLocalDate = day,
				LastLocalDate = day,
				StartsOnUtc = DateTime.SpecifyKind(day.Add(from).DepartmentLocalToUtc(department), DateTimeKind.Utc),
				EndsOnUtc = DateTime.SpecifyKind(day.Add(to).DepartmentLocalToUtc(department), DateTimeKind.Utc),
				IsPartial = true
			};
		}

		/// <summary>The window of a stored request.</summary>
		public static TimeOffWindow Of(TimeOffRequest request, Department department)
		{
			if (request == null || department == null)
				return null;

			var first = TrainingDueDates.LocalDate(request.StartsOnUtc, department);
			var last = TrainingDueDates.LocalDate(request.EndsOnUtc.AddTicks(-1), department);
			return new TimeOffWindow
			{
				StartsOnUtc = request.StartsOnUtc,
				EndsOnUtc = request.EndsOnUtc,
				IsPartial = request.IsPartial,
				FirstLocalDate = first,
				LastLocalDate = last < first ? first : last
			};
		}

		public static bool Overlaps(DateTime aStart, DateTime aEnd, DateTime bStart, DateTime bEnd) => aStart < bEnd && bStart < aEnd;

		/// <summary>The slot scope for <see cref="TimeOffPolicy.MaxOffPerDay"/>: the policy's group (0 for the department default).</summary>
		public static string DayScope(int? departmentGroupId) => "day:" + (departmentGroupId ?? 0);

		/// <summary>The slot scope for <see cref="TimeOffPolicy.MaxOffPerShiftDay"/>: one shift day within the policy's group (0 for the
		/// department default), so each policy's limit counts only its own members, as <see cref="DayScope"/> does.</summary>
		public static string ShiftDayScope(int shiftDayId, int? departmentGroupId) => "shiftday:" + shiftDayId + ":" + (departmentGroupId ?? 0);

		/// <summary>The start every <see cref="ShiftDayScope"/> of one shift day shares, whatever the policy group.</summary>
		public static string ShiftDayScopePrefix(int shiftDayId) => "shiftday:" + shiftDayId + ":";

		/// <summary>The shift day a <see cref="ShiftDayScope"/> key names; false for any other scope (a <see cref="DayScope"/>).</summary>
		public static bool TryParseShiftDayScope(string scopeKey, out int shiftDayId)
		{
			shiftDayId = 0;
			const string prefix = "shiftday:";
			if (string.IsNullOrEmpty(scopeKey) || !scopeKey.StartsWith(prefix, StringComparison.Ordinal))
				return false;
			var rest = scopeKey.Substring(prefix.Length);
			var colon = rest.IndexOf(':');
			return colon > 0 && int.TryParse(rest.Substring(0, colon), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out shiftDayId)
				&& shiftDayId > 0;
		}

		/// <summary>Checks a submission. Slot limits are checked by the service against the claims (they need counts).</summary>
		public static TimeOffRefusals Validate(TimeOffSubmitCheck c)
		{
			if (c == null || c.Window == null || c.Policy == null)
				return TimeOffRefusals.InvalidRequest;

			var type = c.Type;
			if (type == null || type.IsArchived)
				return TimeOffRefusals.TypeNotFound;

			var w = c.Window;
			if (w.EndsOnUtc <= w.StartsOnUtc || w.LastLocalDate < w.FirstLocalDate)
				return TimeOffRefusals.InvalidRequest;

			if (w.IsPartial && !type.AllowPartialDay)
				return TimeOffRefusals.PartialNotAllowed;

			var reason = c.Reason?.Trim();
			if (!string.IsNullOrEmpty(reason) && reason.Length > TimeOffRequest.MaxReasonLength)
				return TimeOffRefusals.InvalidRequest;

			if (type.RequiresReason && string.IsNullOrEmpty(reason))
				return TimeOffRefusals.ReasonRequired;

			if (w.Days > Math.Min(c.Policy.MaxRequestDays ?? MaxRequestDaysCap, MaxRequestDaysCap))
				return TimeOffRefusals.TooLong;

			if (!c.RecordedBySupervisor)
			{
				if (type.MinNoticeHours > 0)
				{
					if ((w.StartsOnUtc - c.NowUtc).TotalHours < type.MinNoticeHours)
						return TimeOffRefusals.NotEnoughNotice;
				}
				else if (w.FirstLocalDate < c.TodayLocal.Date.AddDays(-MaxRetroDays))
				{
					return TimeOffRefusals.TooLate;
				}

				if (c.Policy.MaxAdvanceDays.HasValue && w.FirstLocalDate > c.TodayLocal.Date.AddDays(c.Policy.MaxAdvanceDays.Value))
					return TimeOffRefusals.TooFarAhead;

				if (!type.ExemptFromLimits && (c.Blackouts ?? Array.Empty<TimeOffBlackout>()).Any(b => w.LocalDates().Any(b.Covers)))
					return TimeOffRefusals.Blackout;
			}
			else if (w.FirstLocalDate < c.TodayLocal.Date.AddDays(-MaxRetroDays))
			{
				return TimeOffRefusals.TooLate;
			}

			if ((c.MemberLiveRequests ?? Array.Empty<TimeOffRequest>()).Any(r => r != null && r.IsLive && Overlaps(r.StartsOnUtc, r.EndsOnUtc, w.StartsOnUtc, w.EndsOnUtc)))
				return TimeOffRefusals.Overlaps;

			return TimeOffRefusals.None;
		}

		/// <summary>
		/// Hours the window takes out of the member's rostered shifts (<paramref name="rostered"/>, UTC), or the window's own length when
		/// they are rostered on none (a volunteer's day off still counts its hours for auto-approval).
		/// </summary>
		public static (decimal Hours, int ShiftDays) MeasureHours(TimeOffWindow window, IEnumerable<(DateTime StartUtc, DateTime EndUtc)> rostered)
		{
			if (window == null)
				return (0m, 0);

			var hours = 0d;
			var days = 0;
			foreach (var (start, end) in rostered ?? Enumerable.Empty<(DateTime, DateTime)>())
			{
				var from = start > window.StartsOnUtc ? start : window.StartsOnUtc;
				var to = end < window.EndsOnUtc ? end : window.EndsOnUtc;
				if (to <= from)
					continue;
				hours += (to - from).TotalHours;
				days++;
			}

			return days == 0 ? (window.LengthHours, 0) : (Math.Round((decimal)hours, 2), days);
		}

		/// <summary>Approved on submission: the type needs no approval, or the request is within the policy's auto-approve hours.</summary>
		public static bool AutoApproves(TimeOffType type, TimeOffPolicy policy, decimal hours) =>
			type != null && (!type.RequiresApproval || (policy?.AutoApproveMaxHours is decimal max && max > 0 && hours <= max));

		/// <summary>The request waited past the policy's escalation hours and the backup approvers were not told yet.</summary>
		public static bool EscalationDue(TimeOffRequest request, TimeOffPolicy policy, DateTime nowUtc) =>
			request != null && request.IsPending && !request.EscalatedOn.HasValue && request.ApprovalMode == (int)TimeOffApprovalModes.Supervisors &&
			policy?.EscalateAfterHours is int hours && hours > 0 && nowUtc >= request.SubmittedOn.AddHours(hours);

		/// <summary>Whether the member themself may withdraw (pending) or cancel (approved) the request now.</summary>
		public static TimeOffRefusals CanMemberCancel(TimeOffRequest request, TimeOffPolicy policy, DateTime nowUtc)
		{
			if (request == null)
				return TimeOffRefusals.InvalidRequest;
			// A relief day (SM3) is owned by its rotation's relief ledger and is cancelled there; a bid pick's time off (SM8) by its round.
			if (request.IsOwned)
				return TimeOffRefusals.NotAllowed;
			if (request.IsPending)
				return TimeOffRefusals.None;
			if (!request.IsApproved)
				return TimeOffRefusals.NotPending;
			if (request.EndsOnUtc <= nowUtc || request.StartsOnUtc <= nowUtc)
				return TimeOffRefusals.TooLate;
			if (policy?.MemberCancelUntilHours is not int hours)
				return TimeOffRefusals.NotAllowed;
			return nowUtc <= request.StartsOnUtc.AddHours(-hours) ? TimeOffRefusals.None : TimeOffRefusals.TooLate;
		}

		/// <summary>An approved request that is running now can end early (the member came back).</summary>
		public static bool CanEndEarly(TimeOffRequest request, DateTime nowUtc) =>
			request != null && !request.IsOwned && request.IsApproved && request.StartsOnUtc < nowUtc && request.EndsOnUtc > nowUtc;
	}

	/// <summary>Who may decide and who may see a request's type and reason (shifts plan §12.4, D14).</summary>
	public static class TimeOffAuthority
	{
		/// <summary>An approver of the member's policy in Supervisors mode: department admins, the admins of the member's group (when the
		/// policy allows), and members of the policy's approver roles.</summary>
		public static bool IsPolicyApprover(TimeOffActor actor, TimeOffPolicy policy, int? memberGroupId)
		{
			if (actor == null || policy == null)
				return false;
			if (actor.IsDepartmentAdmin)
				return true;
			if (policy.GroupAdminsApprove && memberGroupId.HasValue && actor.AdminOfGroupIds != null && actor.AdminOfGroupIds.Contains(memberGroupId.Value))
				return true;
			return actor.RoleIds != null && policy.GetApproverRoleIds().Any(actor.RoleIds.Contains);
		}

		/// <summary>An Approve Time Off holder for this member (lock to group: only members of the holder's own group).</summary>
		public static bool CanOverride(TimeOffActor actor, int? memberGroupId)
		{
			if (actor == null)
				return false;
			if (actor.IsDepartmentAdmin)
				return true;
			if (!actor.HoldsApproveTimeOff)
				return false;
			return !actor.ApproveTimeOffLockedToGroup || (memberGroupId.HasValue && actor.GroupId == memberGroupId);
		}

		/// <summary>How <paramref name="actor"/> may approve or deny <paramref name="request"/>.</summary>
		public static TimeOffDecideRights DecideRights(TimeOffActor actor, TimeOffRequest request, TimeOffPolicy policy, int? memberGroupId)
		{
			if (actor == null || request == null || string.IsNullOrWhiteSpace(actor.UserId))
				return TimeOffDecideRights.None;

			if (string.Equals(actor.UserId, request.UserId, StringComparison.OrdinalIgnoreCase))
				return actor.IsDepartmentAdmin ? TimeOffDecideRights.OutsideChain : TimeOffDecideRights.None;

			var chain = request.ApprovalMode == (int)TimeOffApprovalModes.ApprovalChain && request.ApprovalRequestId.HasValue;
			if (!chain && IsPolicyApprover(actor, policy, memberGroupId))
				return TimeOffDecideRights.InPolicy;

			return CanOverride(actor, memberGroupId) ? TimeOffDecideRights.OutsideChain : TimeOffDecideRights.None;
		}

		/// <summary>True when a self-decision is attempted by someone who is not a department admin.</summary>
		public static bool IsRefusedSelfApproval(TimeOffActor actor, TimeOffRequest request) =>
			actor != null && request != null && !actor.IsDepartmentAdmin && string.Equals(actor.UserId, request.UserId, StringComparison.OrdinalIgnoreCase);

		/// <summary>May see the request's type, reason, notes and documents: the member, the policy's approvers and override holders. Everyone
		/// else sees only "Off" (D14).</summary>
		public static bool SeesDetails(TimeOffActor viewer, TimeOffRequest request, TimeOffPolicy policy, int? memberGroupId)
		{
			if (viewer == null || request == null)
				return false;
			if (string.Equals(viewer.UserId, request.UserId, StringComparison.OrdinalIgnoreCase))
				return true;
			return IsPolicyApprover(viewer, policy, memberGroupId) || CanOverride(viewer, memberGroupId);
		}

		/// <summary>May record time off for someone else (a supervisor taking a sick call): an approver of that member, or an override holder.</summary>
		public static bool CanRecordFor(TimeOffActor actor, TimeOffPolicy policy, int? memberGroupId) =>
			IsPolicyApprover(actor, policy, memberGroupId) || CanOverride(actor, memberGroupId);
	}
}

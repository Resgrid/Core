using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Resgrid.Model.Services;

namespace Resgrid.Model.ShiftWorkspace
{
	/// <summary>Every roster change asks "This day only / From this day on" (shifts plan §5.3, VS9).</summary>
	public enum RosterChangeScopes
	{
		/// <summary>Per-day sign-up rows (SupervisorAssigned / Removal) on the chosen days only.</summary>
		DayOnly = 0,

		/// <summary>The effective-dated standing roster (ShiftPersons) from the day on; days before it never change.</summary>
		FromThisDayOn = 1
	}

	public enum RosterChangeKinds
	{
		Add = 1,
		Remove = 2,
		/// <summary>From one group to another on the same shift.</summary>
		Move = 3
	}

	/// <summary>How a template or a copied day meets the target day's roster.</summary>
	public enum RosterApplyModes
	{
		/// <summary>Add whoever the source has and the target lacks; nobody is taken off.</summary>
		Merge = 0,

		/// <summary>Also take off whoever the target has and the source does not (in the groups the source covers).</summary>
		Replace = 1
	}

	public enum RosterChangeItemStates
	{
		/// <summary>Preview: would be applied.</summary>
		Apply = 0,

		/// <summary>Already so (idempotent re-run).</summary>
		NoChange = 1,

		/// <summary>Not applicable (member no longer in the department, group gone, no shift day, outside the caller's groups...).</summary>
		Skipped = 2,

		/// <summary>Refused by a labor rule (Block, or RequireReason without a reason).</summary>
		Blocked = 3,

		/// <summary>Apply: written.</summary>
		Applied = 4,

		/// <summary>Apply: the write was refused or failed.</summary>
		Failed = 5
	}

	/// <summary>One requested change of one member.</summary>
	public sealed class RosterChange
	{
		public RosterChangeKinds Kind { get; set; }

		public string UserId { get; set; }

		/// <summary>Remove / Move: the group the member leaves (Remove with null = every group).</summary>
		public int? FromGroupId { get; set; }

		/// <summary>Add / Move: the group the member joins (null on a shift without groups).</summary>
		public int? ToGroupId { get; set; }

		public static RosterChange Add(string userId, int? groupId) => new RosterChange { Kind = RosterChangeKinds.Add, UserId = userId, ToGroupId = groupId };

		public static RosterChange Remove(string userId, int? groupId) => new RosterChange { Kind = RosterChangeKinds.Remove, UserId = userId, FromGroupId = groupId };

		public static RosterChange Move(string userId, int? fromGroupId, int? toGroupId) =>
			new RosterChange { Kind = RosterChangeKinds.Move, UserId = userId, FromGroupId = fromGroupId, ToGroupId = toGroupId };
	}

	/// <summary>Who asks, with their shift management scope (group admins act on their groups only) and request details for the audit.</summary>
	public sealed class RosterChangeActor
	{
		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		public ShiftManagementScope Scope { get; set; } = ShiftManagementScope.None();

		public string IpAddress { get; set; }

		public string UserAgent { get; set; }
	}

	/// <summary>A bulk change: one-time on a set of days (DayOnly) or permanent from a day (FromThisDayOn, exactly one date).</summary>
	public sealed class RosterChangeRequest
	{
		public int ShiftId { get; set; }

		public RosterChangeScopes Scope { get; set; }

		/// <summary>Department-local dates. FromThisDayOn: one date, the first day the change applies.</summary>
		public List<DateTime> Dates { get; set; } = new List<DateTime>();

		public List<RosterChange> Changes { get; set; } = new List<RosterChange>();

		public string LaborRuleReason { get; set; }

		/// <summary>Recorded on day-only removals (shown to the member).</summary>
		public string Note { get; set; }
	}

	/// <summary>Copy a day or a week (or up to 14 days) of one shift's roster onto other days of the same or another shift (day-only edits).</summary>
	public sealed class RosterCopyRequest
	{
		public int SourceShiftId { get; set; }

		public DateTime SourceStart { get; set; }

		/// <summary>1 = copy a day, 7 = copy a week (1..14).</summary>
		public int Days { get; set; } = 1;

		/// <summary>0 = the source shift.</summary>
		public int TargetShiftId { get; set; }

		public DateTime TargetStart { get; set; }

		public RosterApplyModes Mode { get; set; }

		/// <summary>Only this group's members (and, in Replace mode, only this group is cleared).</summary>
		public int? GroupId { get; set; }

		public string LaborRuleReason { get; set; }

		public string Note { get; set; }
	}

	/// <summary>Apply a day roster template to days of a shift (day-only), or to its standing roster from a day (FromThisDayOn).</summary>
	public sealed class RosterTemplateApplyRequest
	{
		public int ShiftTemplateId { get; set; }

		/// <summary>0 = the shift the template was saved from.</summary>
		public int ShiftId { get; set; }

		public List<DateTime> Dates { get; set; } = new List<DateTime>();

		public RosterChangeScopes Scope { get; set; }

		public RosterApplyModes Mode { get; set; }

		public string LaborRuleReason { get; set; }

		public string Note { get; set; }
	}

	/// <summary>One change on one day (or from one day), as previewed and as applied.</summary>
	public sealed class RosterChangeItem
	{
		public int ShiftId { get; set; }

		public int? ShiftDayId { get; set; }

		/// <summary>Department-local date (FromThisDayOn: the first day).</summary>
		public DateTime Date { get; set; }

		public RosterChangeScopes Scope { get; set; }

		public RosterChangeKinds Kind { get; set; }

		public string UserId { get; set; }

		public int? FromGroupId { get; set; }

		public int? ToGroupId { get; set; }

		public RosterChangeItemStates State { get; set; }

		/// <summary>Why it is skipped, blocked or failed (snake_case, see <see cref="RosterChangeReasons"/>); empty otherwise.</summary>
		public string Reason { get; set; } = "";

		/// <summary>Goes ahead, but: <see cref="RosterChangeReasons.QualificationMissing"/>, <see cref="RosterChangeReasons.OnLeave"/>,
		/// <see cref="RosterChangeReasons.LaborRuleWarning"/>.</summary>
		public List<string> Warnings { get; set; } = new List<string>();

		public RosterChangeItem Clone() => (RosterChangeItem)MemberwiseClone();
	}

	public sealed class RosterChangeCounts
	{
		public int Apply { get; set; }
		public int NoChange { get; set; }
		public int Skipped { get; set; }
		public int Blocked { get; set; }
		public int Applied { get; set; }
		public int Failed { get; set; }
		public int Added { get; set; }
		public int Removed { get; set; }
		public int Moved { get; set; }

		public static RosterChangeCounts Of(IEnumerable<RosterChangeItem> items)
		{
			var list = (items ?? Enumerable.Empty<RosterChangeItem>()).Where(x => x != null).ToList();
			bool Doing(RosterChangeItem x) => x.State == RosterChangeItemStates.Apply || x.State == RosterChangeItemStates.Applied;
			return new RosterChangeCounts
			{
				Apply = list.Count(x => x.State == RosterChangeItemStates.Apply),
				NoChange = list.Count(x => x.State == RosterChangeItemStates.NoChange),
				Skipped = list.Count(x => x.State == RosterChangeItemStates.Skipped),
				Blocked = list.Count(x => x.State == RosterChangeItemStates.Blocked),
				Applied = list.Count(x => x.State == RosterChangeItemStates.Applied),
				Failed = list.Count(x => x.State == RosterChangeItemStates.Failed),
				Added = list.Count(x => Doing(x) && x.Kind == RosterChangeKinds.Add),
				Removed = list.Count(x => Doing(x) && x.Kind == RosterChangeKinds.Remove),
				Moved = list.Count(x => Doing(x) && x.Kind == RosterChangeKinds.Move)
			};
		}
	}

	/// <summary>A preview (nothing written) or the result of applying it.</summary>
	public sealed class RosterChangeOutcome
	{
		/// <summary>A refusal of the whole request (snake_case), or empty.</summary>
		public string Error { get; set; } = "";

		public bool Applied { get; set; }

		/// <summary>A labor rule needs a reason: resend with one.</summary>
		public bool RequiresReason { get; set; }

		/// <summary>A labor rule blocks at least one change and the caller may not override it.</summary>
		public bool Blocked { get; set; }

		public List<RosterChangeItem> Items { get; set; } = new List<RosterChangeItem>();

		public RosterChangeCounts Counts => RosterChangeCounts.Of(Items);

		/// <summary>The labor rule gate of every Add (null when labor rules are off or nothing was added).</summary>
		public LaborRuleGate LaborGate { get; set; }

		/// <summary>A template id (save) or a new shift id (create from template).</summary>
		public int? Id { get; set; }

		public bool Success => String.IsNullOrEmpty(Error);

		public static RosterChangeOutcome Fail(string error) => new RosterChangeOutcome { Error = error ?? RosterChangeReasons.InvalidRequest };
	}

	/// <summary>The snake_case codes of roster change refusals, item reasons and warnings (API clients translate them).</summary>
	public static class RosterChangeReasons
	{
		public const string NotFound = "not_found";
		public const string NotAllowed = "not_allowed";
		public const string InvalidRequest = "invalid_request";
		public const string InvalidScope = "invalid_scope";
		public const string TooMany = "too_many";
		public const string NameRequired = "name_required";
		public const string NameTooLong = "name_too_long";
		public const string NotMember = "not_member";
		public const string InvalidGroup = "invalid_group";
		public const string DayInPast = "day_in_past";
		public const string NoShiftDay = "no_shift_day";
		public const string AlreadyOn = "already_on";
		public const string NotOn = "not_on";
		public const string NotAssignedShift = "not_assigned_shift";
		public const string LaborRuleBlocked = "labor_rule_blocked";
		public const string RequiresReason = "requires_reason";
		public const string Failed = "failed";
		public const string QualificationMissing = "qualification_missing";
		public const string OnLeave = "on_leave";
		public const string LaborRuleWarning = "labor_rule_warning";
		public const string EmptyTemplate = "empty_template";
	}

	/// <summary>A waitlisted member of a shift day's group, in promotion order (sign-up time, then id).</summary>
	public sealed class ShiftWaitlistEntry
	{
		public int ShiftSignupId { get; set; }

		public int ShiftId { get; set; }

		public int ShiftDayId { get; set; }

		public string UserId { get; set; }

		public int? GroupId { get; set; }

		/// <summary>1-based place in the group's waitlist.</summary>
		public int Position { get; set; }

		public DateTime SignedUpOnUtc { get; set; }
	}

	/// <summary><see cref="ShiftTemplateKinds.DayRoster"/> payload: who sits where (ids only).</summary>
	public sealed class DayRosterTemplatePayload
	{
		public List<DayRosterTemplateEntry> Entries { get; set; } = new List<DayRosterTemplateEntry>();
	}

	public sealed class DayRosterTemplateEntry
	{
		public string UserId { get; set; }

		public int? GroupId { get; set; }

		/// <summary>The member's roles when saved (information; applying re-reads current roles).</summary>
		public List<int> RoleIds { get; set; } = new List<int>();
	}

	/// <summary><see cref="ShiftTemplateKinds.ShiftDefinition"/> payload: times, groups with their role needs, and positions (ids only).</summary>
	public sealed class ShiftDefinitionTemplatePayload
	{
		public int? StartMinuteOfDay { get; set; }

		public int? DurationMinutes { get; set; }

		public string StartTime { get; set; }

		public string EndTime { get; set; }

		public string Color { get; set; }

		public string Code { get; set; }

		public int AssignmentType { get; set; }

		public bool RequireApproval { get; set; }

		public List<ShiftDefinitionTemplateGroup> Groups { get; set; } = new List<ShiftDefinitionTemplateGroup>();

		public List<ShiftDefinitionTemplatePosition> Positions { get; set; } = new List<ShiftDefinitionTemplatePosition>();
	}

	public sealed class ShiftDefinitionTemplateGroup
	{
		public int GroupId { get; set; }

		public List<ShiftDefinitionTemplateRole> Roles { get; set; } = new List<ShiftDefinitionTemplateRole>();
	}

	public sealed class ShiftDefinitionTemplateRole
	{
		public int RoleId { get; set; }

		public int Required { get; set; }

		public int Optional { get; set; }
	}

	public sealed class ShiftDefinitionTemplatePosition
	{
		public string Name { get; set; }

		public int? GroupId { get; set; }

		public int? RoleId { get; set; }

		public int? UnitId { get; set; }

		public int MinimumCount { get; set; } = 1;

		public bool IsRequired { get; set; } = true;

		public int QualificationMode { get; set; }

		public int? ActiveFromMinute { get; set; }

		public int? ActiveToMinute { get; set; }

		public int SortOrder { get; set; }
	}

	/// <summary>Reads and writes <see cref="ShiftTemplate.PayloadJson"/> and says who may change a template.</summary>
	public static class ShiftTemplatePayloads
	{
		public const int MaxNameLength = 200;

		public static DayRosterTemplatePayload ReadDayRoster(ShiftTemplate template) => Read<DayRosterTemplatePayload>(template, ShiftTemplateKinds.DayRoster);

		public static ShiftDefinitionTemplatePayload ReadDefinition(ShiftTemplate template) =>
			Read<ShiftDefinitionTemplatePayload>(template, ShiftTemplateKinds.ShiftDefinition);

		public static string Write(object payload) => JsonConvert.SerializeObject(payload);

		/// <summary>
		/// Rename / delete: a whole-department supervisor, a supervisor of the template's group, or the supervisor who saved it. Anyone with
		/// Shift_View may read templates; applying one is checked change by change against the caller's groups.
		/// </summary>
		public static bool CanManage(ShiftManagementScope scope, ShiftTemplate template, string userId)
		{
			if (scope == null || template == null || !scope.IsSupervisor)
				return false;

			if (scope.AllGroups)
				return true;

			if (template.DepartmentGroupId.HasValue && scope.CanManageGroup(template.DepartmentGroupId))
				return true;

			return !String.IsNullOrWhiteSpace(userId) && String.Equals(template.CreatedByUserId, userId, StringComparison.OrdinalIgnoreCase);
		}

		private static T Read<T>(ShiftTemplate template, ShiftTemplateKinds kind) where T : class, new()
		{
			if (template == null || template.Kind != (int)kind || String.IsNullOrWhiteSpace(template.PayloadJson))
				return new T();

			try
			{
				return JsonConvert.DeserializeObject<T>(template.PayloadJson) ?? new T();
			}
			catch (JsonException)
			{
				return new T();
			}
		}
	}
}

using System.Collections.Generic;
using Resgrid.Web.Services.Models.v4.LaborRules;

namespace Resgrid.Web.Services.Models.v4.ShiftRosterChanges
{
	/// <summary>One change of one member: Kind 1 Add | 2 Remove | 3 Move.</summary>
	public class RosterChangeInput
	{
		/// <summary>1 Add, 2 Remove, 3 Move</summary>
		public int Kind { get; set; }

		/// <summary>The member</summary>
		public string UserId { get; set; }

		/// <summary>Remove / Move: the group the member leaves (Remove with none = every group)</summary>
		public int? FromGroupId { get; set; }

		/// <summary>Add / Move: the group the member joins</summary>
		public int? ToGroupId { get; set; }
	}

	/// <summary>A bulk change: one-time on days (Scope 0) or permanent from one day (Scope 1)</summary>
	public class RosterBulkInput
	{
		/// <summary>The shift</summary>
		public int ShiftId { get; set; }

		/// <summary>0 This day only (the dates given), 1 From this day on (exactly one date)</summary>
		public int Scope { get; set; }

		/// <summary>Department-local dates, yyyy-MM-dd</summary>
		public List<string> Dates { get; set; } = new List<string>();

		/// <summary>The changes, applied on every date</summary>
		public List<RosterChangeInput> Changes { get; set; } = new List<RosterChangeInput>();

		/// <summary>Labor rules: the reason to go ahead with RequireReason / overridable Block findings</summary>
		public string LaborRuleReason { get; set; }

		/// <summary>Shown to members taken off a day</summary>
		public string Note { get; set; }
	}

	/// <summary>Copy a day (Days 1) or week (Days 7) of a shift's roster onto other days</summary>
	public class RosterCopyInput
	{
		/// <summary>The shift copied from</summary>
		public int SourceShiftId { get; set; }

		/// <summary>First department-local day copied from, yyyy-MM-dd</summary>
		public string SourceStart { get; set; }

		/// <summary>Days copied, 1..14</summary>
		public int Days { get; set; } = 1;

		/// <summary>The shift copied to (none or 0 = the source shift)</summary>
		public int? TargetShiftId { get; set; }

		/// <summary>First department-local day copied to, yyyy-MM-dd</summary>
		public string TargetStart { get; set; }

		/// <summary>0 Merge (add only), 1 Replace (also take off whoever the source does not have)</summary>
		public int Mode { get; set; }

		/// <summary>Only this group</summary>
		public int? GroupId { get; set; }

		/// <summary>Labor rules reason</summary>
		public string LaborRuleReason { get; set; }

		/// <summary>Shown to members taken off a day</summary>
		public string Note { get; set; }
	}

	/// <summary>Save a day's roster (one group or the whole shift) as a template</summary>
	public class SaveDayTemplateInput
	{
		/// <summary>The shift day</summary>
		public int ShiftDayId { get; set; }

		/// <summary>Template name (200 characters at most)</summary>
		public string Name { get; set; }

		/// <summary>Only this group (required for a group supervisor)</summary>
		public int? GroupId { get; set; }
	}

	/// <summary>Save a shift's times, groups and positions as a template</summary>
	public class SaveShiftTemplateInput
	{
		/// <summary>The shift</summary>
		public int ShiftId { get; set; }

		/// <summary>Template name</summary>
		public string Name { get; set; }
	}

	/// <summary>Rename a template</summary>
	public class RenameTemplateInput
	{
		/// <summary>The template</summary>
		public int ShiftTemplateId { get; set; }

		/// <summary>New name</summary>
		public string Name { get; set; }
	}

	/// <summary>Delete a template</summary>
	public class DeleteTemplateInput
	{
		/// <summary>The template</summary>
		public int ShiftTemplateId { get; set; }
	}

	/// <summary>Apply a day roster template</summary>
	public class ApplyTemplateInput
	{
		/// <summary>The template</summary>
		public int ShiftTemplateId { get; set; }

		/// <summary>The shift (none or 0 = the template's)</summary>
		public int? ShiftId { get; set; }

		/// <summary>Department-local dates, yyyy-MM-dd (Scope 1: exactly one, the first day)</summary>
		public List<string> Dates { get; set; } = new List<string>();

		/// <summary>0 This day only, 1 From this day on</summary>
		public int Scope { get; set; }

		/// <summary>0 Merge, 1 Replace</summary>
		public int Mode { get; set; }

		/// <summary>Labor rules reason</summary>
		public string LaborRuleReason { get; set; }

		/// <summary>Shown to members taken off a day</summary>
		public string Note { get; set; }
	}

	/// <summary>Create a shift from a shift definition template</summary>
	public class CreateShiftFromTemplateInput
	{
		/// <summary>The template</summary>
		public int ShiftTemplateId { get; set; }

		/// <summary>The new shift's name</summary>
		public string Name { get; set; }

		/// <summary>The new shift's days, yyyy-MM-dd</summary>
		public List<string> Days { get; set; } = new List<string>();
	}

	/// <summary>Join or leave a day's waitlist</summary>
	public class WaitlistInput
	{
		/// <summary>The shift day</summary>
		public int ShiftDayId { get; set; }

		/// <summary>The group (none on a shift without groups; Leave with none = every group)</summary>
		public int? GroupId { get; set; }
	}

	/// <summary>The result of a roster change, copy, template write or apply</summary>
	public class RosterChangeResult : StandardApiResponseV4Base
	{
		/// <summary>The template id (template writes) or the new shift id (create from template)</summary>
		public string Id { get; set; } = "";

		/// <summary>Why the request was refused (snake_case), empty on success</summary>
		public string ErrorCode { get; set; } = "";

		/// <summary>Labor rules: send again with LaborRuleReason</summary>
		public bool RequiresReason { get; set; }

		/// <summary>Labor rule findings of the additions</summary>
		public List<LaborRuleFindingData> LaborRuleFindings { get; set; } = new List<LaborRuleFindingData>();

		/// <summary>The planned (preview) or applied changes; null for template writes</summary>
		public RosterChangeOutcomeData Data { get; set; }
	}

	/// <summary>Planned or applied changes</summary>
	public class RosterChangeOutcomeData
	{
		/// <summary>Written (apply)</summary>
		public bool Applied { get; set; }

		/// <summary>A labor rule needs a reason</summary>
		public bool RequiresReason { get; set; }

		/// <summary>A labor rule blocks a change and the caller may not override it</summary>
		public bool Blocked { get; set; }

		/// <summary>Counts by state and kind</summary>
		public RosterChangeCountsData Counts { get; set; } = new RosterChangeCountsData();

		/// <summary>Every change on every day</summary>
		public List<RosterChangeItemData> Items { get; set; } = new List<RosterChangeItemData>();
	}

	/// <summary>Counts of a preview or apply</summary>
	public class RosterChangeCountsData
	{
		/// <summary>Would be applied (preview)</summary>
		public int Apply { get; set; }

		/// <summary>Already so</summary>
		public int NoChange { get; set; }

		/// <summary>Not applicable</summary>
		public int Skipped { get; set; }

		/// <summary>Refused by a labor rule</summary>
		public int Blocked { get; set; }

		/// <summary>Written</summary>
		public int Applied { get; set; }

		/// <summary>Refused or failed on write</summary>
		public int Failed { get; set; }

		/// <summary>Additions applied or to apply</summary>
		public int Added { get; set; }

		/// <summary>Removals applied or to apply</summary>
		public int Removed { get; set; }

		/// <summary>Moves applied or to apply</summary>
		public int Moved { get; set; }
	}

	/// <summary>One change on one day (or from one day)</summary>
	public class RosterChangeItemData
	{
		/// <summary>The shift</summary>
		public int ShiftId { get; set; }

		/// <summary>The shift day (none for a permanent change or a day without a shift day)</summary>
		public int? ShiftDayId { get; set; }

		/// <summary>Department-local day, yyyy-MM-dd (permanent: the first day)</summary>
		public string Date { get; set; }

		/// <summary>0 This day only, 1 From this day on</summary>
		public int Scope { get; set; }

		/// <summary>1 Add, 2 Remove, 3 Move</summary>
		public int Kind { get; set; }

		/// <summary>The member</summary>
		public string UserId { get; set; }

		/// <summary>The member's name</summary>
		public string Name { get; set; }

		/// <summary>Group left</summary>
		public int? FromGroupId { get; set; }

		/// <summary>Group joined</summary>
		public int? ToGroupId { get; set; }

		/// <summary>0 Apply, 1 NoChange, 2 Skipped, 3 Blocked, 4 Applied, 5 Failed</summary>
		public int State { get; set; }

		/// <summary>Why skipped, blocked or failed (snake_case)</summary>
		public string Reason { get; set; }

		/// <summary>qualification_missing, on_leave, labor_rule_warning</summary>
		public List<string> Warnings { get; set; } = new List<string>();
	}

	/// <summary>The department's templates</summary>
	public class ShiftTemplatesResult : StandardApiResponseV4Base
	{
		/// <summary>Templates, newest change first</summary>
		public List<ShiftTemplateData> Data { get; set; } = new List<ShiftTemplateData>();
	}

	/// <summary>One template with its content</summary>
	public class ShiftTemplateResult : StandardApiResponseV4Base
	{
		/// <summary>The template (null when not found)</summary>
		public ShiftTemplateData Data { get; set; }
	}

	/// <summary>A saved day roster or shift definition</summary>
	public class ShiftTemplateData
	{
		/// <summary>Id</summary>
		public int ShiftTemplateId { get; set; }

		/// <summary>1 Day roster, 2 Shift definition</summary>
		public int Kind { get; set; }

		/// <summary>Name</summary>
		public string Name { get; set; }

		/// <summary>The shift a day roster was saved from</summary>
		public int? ShiftId { get; set; }

		/// <summary>That shift's name</summary>
		public string ShiftName { get; set; }

		/// <summary>The group a group template belongs to</summary>
		public int? GroupId { get; set; }

		/// <summary>That group's name</summary>
		public string GroupName { get; set; }

		/// <summary>Members in a day roster</summary>
		public int EntryCount { get; set; }

		/// <summary>Groups in a shift definition</summary>
		public int GroupCount { get; set; }

		/// <summary>UTC, ISO 8601</summary>
		public string CreatedOnUtc { get; set; }

		/// <summary>UTC, ISO 8601</summary>
		public string UpdatedOnUtc { get; set; }

		/// <summary>The caller may rename or delete it</summary>
		public bool CanManage { get; set; }

		/// <summary>Day roster members (GetTemplate only)</summary>
		public List<ShiftTemplateEntryData> Entries { get; set; }

		/// <summary>Shift definition (GetTemplate only)</summary>
		public ShiftTemplateDefinitionData Definition { get; set; }
	}

	/// <summary>A member of a day roster template</summary>
	public class ShiftTemplateEntryData
	{
		/// <summary>The member</summary>
		public string UserId { get; set; }

		/// <summary>Name (empty when no longer a member)</summary>
		public string Name { get; set; }

		/// <summary>Group</summary>
		public int? GroupId { get; set; }

		/// <summary>Group name</summary>
		public string GroupName { get; set; }
	}

	/// <summary>A shift definition template</summary>
	public class ShiftTemplateDefinitionData
	{
		/// <summary>Start, minutes after local midnight</summary>
		public int? StartMinuteOfDay { get; set; }

		/// <summary>Length in minutes</summary>
		public int? DurationMinutes { get; set; }

		/// <summary>Colour</summary>
		public string Color { get; set; }

		/// <summary>Code</summary>
		public string Code { get; set; }

		/// <summary>0 Assigned, 1 Sign-up (ShiftAssignmentTypes)</summary>
		public int AssignmentType { get; set; }

		/// <summary>Sign-ups need approval</summary>
		public bool RequireApproval { get; set; }

		/// <summary>Groups with role needs</summary>
		public List<ShiftTemplateGroupData> Groups { get; set; } = new List<ShiftTemplateGroupData>();

		/// <summary>Positions</summary>
		public List<ShiftTemplatePositionData> Positions { get; set; } = new List<ShiftTemplatePositionData>();
	}

	/// <summary>A group of a shift definition template</summary>
	public class ShiftTemplateGroupData
	{
		/// <summary>Group</summary>
		public int GroupId { get; set; }

		/// <summary>Name (empty when the group is gone)</summary>
		public string Name { get; set; }

		/// <summary>Role needs</summary>
		public List<ShiftTemplateRoleData> Roles { get; set; } = new List<ShiftTemplateRoleData>();
	}

	/// <summary>A role need</summary>
	public class ShiftTemplateRoleData
	{
		/// <summary>Role</summary>
		public int RoleId { get; set; }

		/// <summary>Name (empty when the role is gone)</summary>
		public string Name { get; set; }

		/// <summary>Required count</summary>
		public int Required { get; set; }

		/// <summary>Optional count</summary>
		public int Optional { get; set; }
	}

	/// <summary>A position of a shift definition template</summary>
	public class ShiftTemplatePositionData
	{
		/// <summary>Name</summary>
		public string Name { get; set; }

		/// <summary>Group</summary>
		public int? GroupId { get; set; }

		/// <summary>Required role</summary>
		public int? RoleId { get; set; }

		/// <summary>Unit</summary>
		public int? UnitId { get; set; }

		/// <summary>Minimum count</summary>
		public int MinimumCount { get; set; }

		/// <summary>Required seat</summary>
		public bool IsRequired { get; set; }
	}

	/// <summary>A day's waitlist</summary>
	public class WaitlistResult : StandardApiResponseV4Base
	{
		/// <summary>Entries in promotion order</summary>
		public List<WaitlistEntryData> Data { get; set; } = new List<WaitlistEntryData>();
	}

	/// <summary>A waitlisted member</summary>
	public class WaitlistEntryData
	{
		/// <summary>The waitlist row</summary>
		public int ShiftSignupId { get; set; }

		/// <summary>The member</summary>
		public string UserId { get; set; }

		/// <summary>Name</summary>
		public string Name { get; set; }

		/// <summary>Group</summary>
		public int? GroupId { get; set; }

		/// <summary>Group name</summary>
		public string GroupName { get; set; }

		/// <summary>1-based place in the group's waitlist</summary>
		public int Position { get; set; }

		/// <summary>UTC, ISO 8601</summary>
		public string SignedUpOnUtc { get; set; }

		/// <summary>The caller's own row</summary>
		public bool IsMe { get; set; }
	}

	/// <summary>Join / leave the waitlist</summary>
	public class WaitlistWriteResult : StandardApiResponseV4Base
	{
		/// <summary>The waitlist row (join)</summary>
		public string Id { get; set; } = "";

		/// <summary>Why it was refused (snake_case), empty on success</summary>
		public string ErrorCode { get; set; } = "";

		/// <summary>The caller's place (join)</summary>
		public WaitlistPositionData Data { get; set; }
	}

	/// <summary>A place in a waitlist</summary>
	public class WaitlistPositionData
	{
		/// <summary>1-based place in the group's waitlist</summary>
		public int Position { get; set; }
	}
}

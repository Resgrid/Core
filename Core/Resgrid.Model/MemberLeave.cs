using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	/// <summary>Kinds of leave of absence (R-C2). Append only.</summary>
	public enum MemberLeaveKinds
	{
		Other = 0,
		Medical = 1,
		Military = 2,
		LightDuty = 3,
		Parental = 4
	}

	/// <summary>Where a leave period came from. Append only.</summary>
	public enum MemberLeaveSources
	{
		/// <summary>Entered on the Trainings → Leave of Absence page; edited and removed there.</summary>
		Manual = 0,

		/// <summary>Written by an approved Shifts time-off request (SM4); owned by the request, read-only everywhere else.</summary>
		TimeOff = 1,

		/// <summary>
		/// A relief (Kelly) day a rotation's relief rule granted (SM3); owned by the <see cref="ShiftReliefDay"/> ledger row. Off duty, never
		/// pauses training, so the training leave page does not list it.
		/// </summary>
		Relief = 2,
		/// <summary>
		/// A deployed member held off home rosters for the deployment window (SM5, VS45); owned by the <see cref="ShiftDeploymentHold"/> row.
		/// Off duty, never pauses training, so the training leave page does not list it.
		/// </summary>
		Deployment = 3
	}

	/// <summary>
	/// The one "member is away" record that Shifts, staffing automation, approvals and training all read (shifts plan §4.7, D45).
	/// A period entered by a training officer, or written by an approved Shifts time-off request. Two flags say who honours it:
	/// <see cref="OffDuty"/> takes the member off shift rosters, staffing automation and approval routing (delegation), and
	/// <see cref="PausesTraining"/> pauses training due dates and reminders and shifts them by the leave's length on return (R-C2).
	/// A time-off period never carries the time-off type or reason (D14): its <see cref="Kind"/> is Other and its note is empty.
	/// </summary>
	[Table("MemberLeavePeriods")]
	public class MemberLeavePeriod : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int MemberLeavePeriodId { get; set; }

		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		/// <summary>Start of the first department-local day of leave, UTC.</summary>
		public DateTime StartsOn { get; set; }

		/// <summary>End of the last department-local day of leave, UTC.</summary>
		public DateTime EndsOn { get; set; }

		/// <summary><see cref="MemberLeaveKinds"/>.</summary>
		public int Kind { get; set; }

		public string Note { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		/// <summary><see cref="MemberLeaveSources"/>.</summary>
		public int Source { get; set; }

		/// <summary>The approved time-off request that wrote this period (Source = TimeOff); null for manual periods.</summary>
		public int? TimeOffRequestId { get; set; }

		/// <summary>Training due dates and reminders pause while the period runs (R-C2).</summary>
		public bool PausesTraining { get; set; } = true;

		/// <summary>The member is not working: off shift rosters and staffing automation, and away for approval routing.</summary>
		public bool OffDuty { get; set; } = true;

		[NotMapped]
		[JsonIgnore]
		public bool IsFromTimeOff => Source == (int)MemberLeaveSources.TimeOff;

		[NotMapped]
		[JsonIgnore]
		public bool IsFromRelief => Source == (int)MemberLeaveSources.Relief;

		/// <summary>Written by a deployment hold (SM5, VS45): off duty for the deployment window, never pauses training.</summary>
		[NotMapped]
		[JsonIgnore]
		public bool IsFromDeployment => Source == (int)MemberLeaveSources.Deployment;

		/// <summary>Written by Shifts (time off, relief or a deployment hold) and changed only there.</summary>
		[NotMapped]
		[JsonIgnore]
		public bool IsSystemOwned => Source != (int)MemberLeaveSources.Manual;

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return MemberLeavePeriodId; }
			set { MemberLeavePeriodId = (int)value; }
		}

		[NotMapped]
		public string TableName => "MemberLeavePeriods";

		[NotMapped]
		public string IdName => "MemberLeavePeriodId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "IsFromTimeOff", "IsFromRelief", "IsFromDeployment", "IsSystemOwned" };
	}

	/// <summary>Which readers honour which leave periods (D45). Pure; every reader filters through here.</summary>
	public static class MemberLeaveRules
	{
		/// <summary>A manual period is off duty unless it is light duty (the member still works, with restrictions).</summary>
		public static bool DefaultOffDuty(MemberLeaveKinds kind) => kind != MemberLeaveKinds.LightDuty;

		/// <summary>The periods that pause training.</summary>
		public static IEnumerable<MemberLeavePeriod> TrainingPauses(IEnumerable<MemberLeavePeriod> leaves) =>
			(leaves ?? Enumerable.Empty<MemberLeavePeriod>()).Where(l => l != null && l.PausesTraining);

		/// <summary>The periods that take the member off duty.</summary>
		public static IEnumerable<MemberLeavePeriod> OffDutyPeriods(IEnumerable<MemberLeavePeriod> leaves) =>
			(leaves ?? Enumerable.Empty<MemberLeavePeriod>()).Where(l => l != null && l.OffDuty);

		/// <summary>True when an off-duty period of <paramref name="userId"/> covers <paramref name="utc"/> (start inclusive, end exclusive).</summary>
		public static bool IsOffDutyAt(IEnumerable<MemberLeavePeriod> leaves, string userId, DateTime utc) =>
			OffDutyPeriods(leaves).Any(l => String.Equals(l.UserId, userId, StringComparison.OrdinalIgnoreCase) && l.StartsOn <= utc && l.EndsOn > utc);

		/// <summary>
		/// The duty-window leave rule, shared by the shift roster and the dispatcher desk so they never disagree. A window that has not started
		/// at <paramref name="nowUtc"/> (planning) is on leave when an off-duty period covers any part of it, so leave from 14:00 takes the
		/// member off tomorrow's 08:00 day; a running window when a period covers its start or now (who is on duty at this moment); a window
		/// that has ended, or one judged without a now, when a period covered its start (the hours worked before the leave stay).
		/// </summary>
		public static bool IsOffDutyForWindow(IEnumerable<MemberLeavePeriod> leaves, string userId, DateTime startUtc, DateTime endUtc, DateTime? nowUtc)
		{
			var periods = OffDutyPeriods(leaves).Where(l => String.Equals(l.UserId, userId, StringComparison.OrdinalIgnoreCase)).ToList();
			if (periods.Count == 0)
				return false;
			if (periods.Any(l => l.StartsOn <= startUtc && l.EndsOn > startUtc))
				return true;
			if (!nowUtc.HasValue)
				return false;

			var now = nowUtc.Value;
			if (now < startUtc)
				return periods.Any(l => l.StartsOn < endUtc && l.EndsOn > startUtc);

			return now < endUtc && periods.Any(l => l.StartsOn <= now && l.EndsOn > now);
		}
	}

	/// <summary>What a member can pin to My Training. Append only.</summary>
	public enum MemberPinnedItemKinds
	{
		/// <summary>A personnel certification record. RefId is the PersonnelCertificationId.</summary>
		Certification = 1,

		/// <summary>A protocol the member marked as a favorite in the library (P1). RefId is the DispatchProtocolId.</summary>
		ProtocolFavorite = 2,

		/// <summary>A protocol the member opened recently (P1, the last few kept). RefId is the DispatchProtocolId; PinnedOn the last view.</summary>
		ProtocolRecent = 3
	}

	/// <summary>An item a member pinned to their My Training page (the Vector "pin to To Do" parity row).</summary>
	[Table("MemberPinnedItems")]
	public class MemberPinnedItem : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int MemberPinnedItemId { get; set; }

		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		public int Kind { get; set; }

		public string RefId { get; set; }

		public DateTime PinnedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return MemberPinnedItemId; }
			set { MemberPinnedItemId = (int)value; }
		}

		[NotMapped]
		public string TableName => "MemberPinnedItems";

		[NotMapped]
		public string IdName => "MemberPinnedItemId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}
}

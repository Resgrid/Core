using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Resgrid.Model.Identity;
using Newtonsoft.Json;
using System.Collections.Generic;

namespace Resgrid.Model
{
	[Table("ShiftSignups")]
	public class ShiftSignup : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int ShiftSignupId { get; set; }

		[Required]
		[ForeignKey("Shift"), DatabaseGenerated(DatabaseGeneratedOption.None)]
		public int ShiftId { get; set; }

		[JsonIgnore]
		public virtual Shift Shift { get; set; }

		[Required]
		[ForeignKey("User"), DatabaseGenerated(DatabaseGeneratedOption.None)]
		public string UserId { get; set; }

		[JsonIgnore]
		public virtual IdentityUser User { get; set; }

		public DateTime SignupTimestamp { get; set; }

		public DateTime ShiftDay { get; set; }

		public bool Denied { get; set; }

		[ForeignKey("Group"), DatabaseGenerated(DatabaseGeneratedOption.None)]
		public int? DepartmentGroupId { get; set; }

		public virtual DepartmentGroup Group { get; set; }

		/// <summary>
		/// The shift requires approval and a supervisor has not yet approved or denied this signup. A pending
		/// signup is shown on the day but does not put the person on duty or count toward the day's needs.
		/// </summary>
		public bool ApprovalPending { get; set; }

		/// <summary>
		/// Set when a supervisor put the person on this day (a single-day roster edit) rather than the person
		/// signing up themselves. Null for self signups.
		/// </summary>
		public string AssignedByUserId { get; set; }

		public string ReviewedByUserId { get; set; }

		public DateTime? ReviewedOn { get; set; }

		public string ReviewNote { get; set; }

		/// <summary>
		/// What the row is (<see cref="ShiftSignupKinds"/>, D20/SF-05, M0446). A <see cref="ShiftSignupKinds.Removal"/> takes the person off
		/// this day in its group only; a denied request (<see cref="ShiftSignupKinds.Signup"/> with <see cref="Denied"/>) affects only that
		/// request. Removals keep <see cref="Denied"/> set so older clients still show them as not on.
		/// </summary>
		public int Kind { get; set; }

		/// <summary>The accepted vacancy window, when this assignment covers a specific part of a shift.</summary>
		public DateTime? AssignedStartsOnUtc { get; set; }

		public DateTime? AssignedEndsOnUtc { get; set; }

		public bool IsRemoval() => Kind == (int)ShiftSignupKinds.Removal;

		[NotMapped]
		public virtual ShiftSignupTrade Trade { get; set; }

		[NotMapped]
		[JsonIgnore]public object IdValue
		{
			get { return ShiftSignupId; }
			set { ShiftSignupId = (int)value; }
		}

		[NotMapped]
		public string TableName => "ShiftSignups";

		[NotMapped]
		public string IdName => "ShiftSignupId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "Shift", "User", "Group", "Trade" };

		public ShiftTradeTypes GetTradeType()
		{
			if (Trade == null)
				return ShiftTradeTypes.None;

			if (Trade.SourceShiftSignupId == ShiftSignupId)
				return ShiftTradeTypes.Source;
			
			return ShiftTradeTypes.Target;
		}

		/// <summary>
		/// The signup puts its person on the day: not denied and not waiting for a supervisor.
		/// </summary>
		public bool IsActive()
		{
			return !Denied && !ApprovalPending;
		}
	}
}
